using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>The memory as the agent meets it: a search tool the model calls after reading the logs, and a prompt paragraph that exists only with it.</summary>
public sealed class IncidentMemoryAgentTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "memory-agent-" + Guid.NewGuid().ToString("N"));

    public IncidentMemoryAgentTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ToolCallMiddleware Middleware() =>
        new(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions()));

    private static readonly IncidentRecord PoolIncident = new(
        "inc-1", new DateTimeOffset(2026, 11, 25, 14, 32, 0, TimeSpan.Zero), "orders-api", RootCauseCategory.DatabaseConnectivity,
        "The Npgsql connection pool is exhausted by a background export job.",
        "Stopped the export job; the pool recovered in seconds.",
        ["logs:orders-api: NpgsqlException the connection pool has been exhausted"], []);

    private async Task<IncidentMemory> MemoryWithAsync(params IncidentRecord[] records)
    {
        var memory = await IncidentMemory.LoadAsync(new HashingEmbeddingGenerator(), Path.Combine(_directory, "incidents.json"), Ct);
        foreach (var record in records)
        {
            await memory.AddAsync(record, Ct);
        }

        return memory;
    }

    private static string AllText(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.Select(m => m.Text));

    private static string ToolResults(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString()));

    private static AIAgent AgentWith(FakeChatClient chat, AIContextProvider? runbooks = null, AIContextProvider? memory = null) =>
        OnCallAssistant.Create(chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware(), contextProvider: runbooks, memoryProvider: memory);

    [Fact]
    public async Task The_model_is_offered_a_search_tool_and_nothing_is_injected_before_it_has_read_anything()
    {
        using var memory = await MemoryWithAsync(PoolIncident);
        var chat = new FakeChatClient().EnqueueText("done");

        await AgentWith(chat, memory: memory.CreateContextProvider()).RunAsync("orders-api error rate above 5%", cancellationToken: Ct);

        var options = Assert.Single(chat.Options);
        Assert.Contains(options!.Tools ?? [], t => t.Name == IncidentMemory.ToolName);
        Assert.DoesNotContain("Past incidents", AllText(chat.Requests.Single()), StringComparison.Ordinal); // on demand: no search before the run
        Assert.Contains(IncidentMemory.ToolName, options.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_the_model_searches_with_the_symptoms_it_found_the_matching_incident_comes_back_with_its_fix()
    {
        using var memory = await MemoryWithAsync(PoolIncident);
        var searches = new List<IReadOnlyList<IncidentHit>>();
        var chat = new FakeChatClient()
            .EnqueueToolCall("c1", IncidentMemory.ToolName, new Dictionary<string, object?> { ["userQuestion"] = "NpgsqlException the connection pool has been exhausted" })
            .EnqueueText("done");

        await AgentWith(chat, memory: memory.CreateContextProvider(onSearch: searches.Add)).RunAsync("what's wrong?", cancellationToken: Ct);

        var returned = ToolResults(chat.Requests[1]);
        Assert.Contains("[inc-1] 2026-11-25 orders-api (DatabaseConnectivity)", returned, StringComparison.Ordinal);
        Assert.Contains("Stopped the export job", returned, StringComparison.Ordinal);
        Assert.Contains("not evidence about the current one", returned, StringComparison.Ordinal);
        Assert.Equal("inc-1", Assert.Single(Assert.Single(searches)).Record.Id);
    }

    [Fact]
    public async Task With_nothing_in_memory_the_tool_says_so_instead_of_returning_an_empty_text()
    {
        using var memory = await MemoryWithAsync();
        var chat = new FakeChatClient()
            .EnqueueToolCall("c1", IncidentMemory.ToolName, new Dictionary<string, object?> { ["userQuestion"] = "anything" })
            .EnqueueText("done");

        await AgentWith(chat, memory: memory.CreateContextProvider()).RunAsync("what's wrong?", cancellationToken: Ct);

        Assert.Equal("No similar past incidents found.", ToolResults(chat.Requests[1]));
    }

    [Fact]
    public async Task Each_paragraph_of_the_prompt_exists_only_with_its_own_provider()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-high-latency.md"), "# slow\n\n## Signals\n\n- p95 above 1500 ms\n", Ct);
        using var runbooks = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);
        using var memory = await MemoryWithAsync();

        async Task<string> InstructionsAsync(AIContextProvider? runbookProvider, AIContextProvider? memoryProvider)
        {
            var chat = new FakeChatClient().EnqueueText("done");
            await AgentWith(chat, runbookProvider, memoryProvider).RunAsync("q", cancellationToken: Ct);
            return Assert.Single(chat.Options)!.Instructions!;
        }

        var none = await InstructionsAsync(null, null);
        var runbooksOnly = await InstructionsAsync(runbooks.CreateContextProvider(), null);
        var memoryOnly = await InstructionsAsync(null, memory.CreateContextProvider());
        var both = await InstructionsAsync(runbooks.CreateContextProvider(), memory.CreateContextProvider());

        Assert.Equal(OnCallAssistant.Instructions, none);                                   // the Phase 1 prompt, untouched
        Assert.Equal(OnCallAssistant.Instructions + OnCallAssistant.RunbookInstructions, runbooksOnly);
        Assert.Equal(OnCallAssistant.Instructions + OnCallAssistant.MemoryInstructions, memoryOnly);
        Assert.Equal(OnCallAssistant.Instructions + OnCallAssistant.RunbookInstructions + OnCallAssistant.MemoryInstructions, both);
    }

    [Fact]
    public async Task Both_providers_work_together_the_runbooks_before_the_run_and_the_memory_as_a_tool()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-high-latency.md"), "# slow\n\n## Signals\n\n- p95 above 1500 ms\n", Ct);
        using var runbooks = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);
        using var memory = await MemoryWithAsync(PoolIncident);
        var chat = new FakeChatClient().EnqueueText("done");

        await AgentWith(chat, runbooks.CreateContextProvider(), memory.CreateContextProvider()).RunAsync("p95 above 1500 ms", cancellationToken: Ct);

        Assert.Contains("Additional Context", AllText(chat.Requests.Single()), StringComparison.Ordinal);       // runbooks, injected
        Assert.Contains(IncidentMemory.ToolName, (Assert.Single(chat.Options)!.Tools ?? []).Select(t => t.Name)); // memory, offered
    }
}
