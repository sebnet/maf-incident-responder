using IncidentResponder.Agents;
using IncidentResponder.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>The runbook provider wired into the agent: what the model receives with and without it.</summary>
public sealed class RunbookContextTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "runbooks-" + Guid.NewGuid().ToString("N"));

    public RunbookContextTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "orders-api-postgres-pool.md"), """
            # orders-api cannot get database connections

            ## Signals

            - Npgsql timeouts waiting for a connection. Pool usage at its maximum.

            ## Mitigation

            - Find the long transactions holding connections and terminate them.
            """);
        File.WriteAllText(Path.Combine(_directory, "orders-api-high-latency.md"), """
            # orders-api slow, no errors

            ## Signals

            - Alert: p95 latency above 1500 ms. Error rate flat.
            """);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ToolCallMiddleware Middleware() =>
        new(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions()));

    private static string AllText(IReadOnlyList<ChatMessage> messages) =>
        string.Join("\n", messages.Select(m => m.Text));

    [Fact]
    public async Task With_a_runbook_provider_the_model_receives_the_closest_sections_with_their_runbook_name()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken);
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware(),
            contextProvider: search.CreateContextProvider(top: 1));

        await agent.RunAsync("Npgsql timeouts, connection pool at maximum", cancellationToken: TestContext.Current.CancellationToken);

        var sent = AllText(chat.Requests.Single());
        Assert.Contains("Additional Context", sent, StringComparison.Ordinal);
        Assert.Contains("SourceDocName: orders-api-postgres-pool", sent, StringComparison.Ordinal);
        Assert.Contains("Pool usage at its maximum", sent, StringComparison.Ordinal); // the "Signals" section: closest to the query
        Assert.DoesNotContain("terminate them", sent, StringComparison.Ordinal);      // "Mitigation" of the same runbook: not top 1
        Assert.DoesNotContain("orders-api-high-latency", sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_a_runbook_provider_the_agent_keeps_its_instructions_and_tools()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken);
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware(),
            contextProvider: search.CreateContextProvider());

        await agent.RunAsync("what's wrong?", cancellationToken: TestContext.Current.CancellationToken);

        var options = Assert.Single(chat.Options);
        Assert.NotNull(options);
        Assert.Contains("on-call SRE assistant", options.Instructions, StringComparison.Ordinal);
        Assert.Contains("runbook:<SourceDocName>", options.Instructions, StringComparison.Ordinal);
        Assert.Contains(options.Tools ?? [], t => t.Name == TelemetryTools.GetErrorLogsName);
        Assert.Equal(OnCallAssistant.Name, agent.Name);
    }

    [Fact]
    public async Task Each_search_logs_which_sections_it_retrieved()
    {
        var embeddings = new HashingEmbeddingGenerator();
        using var search = await RunbookSearch.LoadAsync(embeddings, _directory, TestContext.Current.CancellationToken);
        var logs = new RecordingLoggerFactory();
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware(),
            contextProvider: search.CreateContextProvider(top: 2, loggerFactory: logs));

        await agent.RunAsync("Npgsql timeouts, connection pool at maximum", cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(logs.Entries, e => e.Message.StartsWith("Runbook search", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("orders-api-postgres-pool / Signals", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_search_does_not_stop_the_run_and_is_logged_as_an_error()
    {
        var embeddings = new HashingEmbeddingGenerator();
        using var search = await RunbookSearch.LoadAsync(embeddings, _directory, TestContext.Current.CancellationToken);
        var logs = new RecordingLoggerFactory();
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware(),
            contextProvider: search.CreateContextProvider(loggerFactory: logs));
        embeddings.Fail = true; // the index exists, but embedding the query now fails

        var response = await agent.RunAsync("what's wrong?", cancellationToken: TestContext.Current.CancellationToken);

        // The agent answers without runbooks: MAF swallows the failure. Only the log says it happened.
        Assert.Equal("done", response.Text);
        Assert.DoesNotContain("Additional Context", AllText(chat.Requests.Single()), StringComparison.Ordinal);
        Assert.Contains(logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Failed to search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_a_runbook_provider_the_model_receives_no_additional_context()
    {
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware());

        await agent.RunAsync("Npgsql timeouts, connection pool at maximum", cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("Additional Context", AllText(chat.Requests.Single()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_runbook_provider_the_prompt_is_exactly_the_phase_1_prompt()
    {
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System), Middleware());

        await agent.RunAsync("what's wrong?", cancellationToken: TestContext.Current.CancellationToken);

        var options = Assert.Single(chat.Options);
        Assert.NotNull(options);
        Assert.Equal(OnCallAssistant.Instructions, options.Instructions);
    }
}
