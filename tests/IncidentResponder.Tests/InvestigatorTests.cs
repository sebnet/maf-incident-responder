using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>
/// One investigator of the fan-out. The rule behind most of these tests: it ALWAYS answers with exactly one Finding,
/// because a silent branch makes the fan-in barrier deliver nothing (FanInBarrierTests).
/// </summary>
public sealed class InvestigatorTests
{
    private static readonly Alert OrdersErrors = InvestigationWorkflowTests.OrdersErrors;

    private static readonly Hypothesis CatalogDependency = new(InvestigatorKind.Dependencies, "catalog-api", "catalog-api returns errors to orders-api.");
    private static readonly Hypothesis OrdersApplication = new(InvestigatorKind.Application, "orders-api", "orders-api throws while saving orders.");

    private const string ConfirmedJson = """
        {
          "verdict": "Confirmed",
          "summary": "catalog-api logs 155 x InvalidOperationException: Cannot read item price.",
          "evidence": [ { "source": "logs:catalog-api", "summary": "155 InvalidOperationException: Cannot read item price" } ]
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Triage TriageOf(params Hypothesis[] hypotheses) => new(OrdersErrors, hypotheses);

    private static AIAgent CreateAgent(IChatClient chat, InvestigatorKind kind) =>
        InvestigatorAgent.Create(
            chat,
            new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System).AsAITools(),
            new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions())),
            kind);

    /// <summary>Runs the executor as the only node of a workflow, the way the framework would, and returns what it sent on.</summary>
    private static async Task<Finding> RunNodeAsync(InvestigatorExecutor node, Triage triage)
    {
        var workflow = new WorkflowBuilder(node).WithOutputFrom(node).Build();
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, triage, cancellationToken: Ct);

        Finding? finding = null;
        await foreach (var evt in run.WatchStreamAsync(Ct))
        {
            Assert.False(evt is ExecutorFailedEvent or WorkflowErrorEvent, "The investigator must answer, not fail.");
            finding = evt is WorkflowOutputEvent output && output.Is<Finding>(out var f) ? f : finding;
        }

        return Assert.IsType<Finding>(finding);
    }

    private static InvestigatorExecutor Node(InvestigatorKind kind, IChatClient chat, TimeSpan? timeout = null) =>
        new(kind, CreateAgent(chat, kind), timeout ?? TimeSpan.FromSeconds(30));

    // ---- always answers ----

    [Fact]
    public async Task Answers_Skipped_without_calling_the_model_when_there_is_no_hypothesis_of_its_kind()
    {
        var chat = new FakeChatClient(); // nothing scripted: a model call would throw

        var finding = await RunNodeAsync(Node(InvestigatorKind.Application, chat), TriageOf(CatalogDependency));

        Assert.Equal(FindingStatus.Skipped, finding.Status);
        Assert.Equal(InvestigatorKind.Application, finding.Kind);
        Assert.Empty(chat.Requests);
        Assert.Equal(OrdersErrors, finding.Alert); // the alert travels on, like in every message
    }

    [Fact]
    public async Task Answers_Inconclusive_instead_of_hanging_when_the_model_takes_too_long()
    {
        var finding = await RunNodeAsync(
            Node(InvestigatorKind.Dependencies, new HangingChatClient(), timeout: TimeSpan.FromMilliseconds(200)),
            TriageOf(CatalogDependency));

        Assert.Equal(FindingStatus.Inconclusive, finding.Status);
        Assert.Contains("Timed out", finding.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answers_Inconclusive_with_the_reason_when_the_model_call_fails()
    {
        var chat = new FakeChatClient(); // no scripted response: the fake model throws

        var finding = await RunNodeAsync(Node(InvestigatorKind.Dependencies, chat), TriageOf(CatalogDependency));

        Assert.Equal(FindingStatus.Inconclusive, finding.Status);
        Assert.Contains("The investigation failed", finding.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Answers_Inconclusive_when_the_model_does_not_answer_with_the_report()
    {
        var chat = new FakeChatClient().EnqueueText("Looks like catalog to me.");

        var finding = await RunNodeAsync(Node(InvestigatorKind.Dependencies, chat), TriageOf(CatalogDependency));

        Assert.Equal(FindingStatus.Inconclusive, finding.Status);
        Assert.Contains("The investigation failed", finding.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_not_swallowed_as_a_timeout()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var node = Node(InvestigatorKind.Dependencies, new HangingChatClient());

        // Called directly: the context is not used by this node. Inside a workflow the framework owns the token.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await node.HandleAsync(TriageOf(CatalogDependency), null!, cancelled.Token));
    }

    // ---- what it checks ----

    [Fact]
    public async Task Turns_the_model_report_into_a_finding_with_its_evidence_and_tokens()
    {
        var chat = new FakeChatClient().Enqueue(new ChatResponse(new ChatMessage(ChatRole.Assistant, ConfirmedJson))
        {
            Usage = new UsageDetails { InputTokenCount = 1200, OutputTokenCount = 90 },
        });

        var finding = await RunNodeAsync(Node(InvestigatorKind.Dependencies, chat), TriageOf(CatalogDependency));

        Assert.Equal(FindingStatus.Confirmed, finding.Status);
        Assert.Contains("Cannot read item price", finding.Summary, StringComparison.Ordinal);
        Assert.Equal("logs:catalog-api", Assert.Single(finding.Evidence).Source);
        Assert.Equal((1200, 90), (finding.InputTokens, finding.OutputTokens));
    }

    [Fact]
    public async Task Only_checks_the_hypotheses_of_its_own_kind()
    {
        var chat = new FakeChatClient().EnqueueText(ConfirmedJson);

        await RunNodeAsync(Node(InvestigatorKind.Dependencies, chat), TriageOf(OrdersApplication, CatalogDependency));

        var user = Assert.Single(chat.Requests[0], m => m.Role == ChatRole.User).Text;
        Assert.Contains(CatalogDependency.Statement, user, StringComparison.Ordinal);
        Assert.DoesNotContain(OrdersApplication.Statement, user, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_kind_gets_only_its_own_tools()
    {
        var application = new FakeChatClient().EnqueueText(ConfirmedJson);
        var dependencies = new FakeChatClient().EnqueueText(ConfirmedJson);

        await RunNodeAsync(Node(InvestigatorKind.Application, application), TriageOf(OrdersApplication));
        await RunNodeAsync(Node(InvestigatorKind.Dependencies, dependencies), TriageOf(CatalogDependency));

        Assert.Equal(
            [TelemetryTools.GetErrorLogsName, TelemetryTools.GetTraceName],
            application.Options[0]!.Tools!.Select(t => t.Name).Order());
        Assert.Equal(
            [TelemetryTools.GetErrorLogsName, TelemetryTools.GetMetricName, TelemetryTools.GetTraceName],
            dependencies.Options[0]!.Tools!.Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Sends_the_Report_schema_and_the_kinds_own_instructions()
    {
        var chat = new FakeChatClient().EnqueueText(ConfirmedJson);

        await RunNodeAsync(Node(InvestigatorKind.Dependencies, chat), TriageOf(CatalogDependency));

        var schema = Assert.IsType<ChatResponseFormatJson>(chat.Options[0]?.ResponseFormat).Schema!.Value.GetRawText();
        Assert.Contains("verdict", schema, StringComparison.Ordinal);
        Assert.Contains("RuledOut", schema, StringComparison.Ordinal);
        Assert.DoesNotContain("Skipped", schema, StringComparison.Ordinal); // only code can decide that nothing was checked
        Assert.Contains("Read the error logs of THAT service", chat.Options[0]!.Instructions ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Creating_an_investigator_without_one_of_its_tools_fails_loudly()
    {
        var onlyLogs = new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System).AsAITools().Where(t => t.Name == TelemetryTools.GetErrorLogsName).ToList();

        var ex = Assert.Throws<InvalidOperationException>(() => InvestigatorAgent.Create(
            new FakeChatClient(), onlyLogs,
            new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions())),
            InvestigatorKind.Dependencies));

        Assert.Contains(TelemetryTools.GetMetricName, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_available_kind_has_instructions_and_tools()
    {
        foreach (var kind in Investigators.Available)
        {
            Assert.False(string.IsNullOrWhiteSpace(InvestigatorAgent.InstructionsFor(kind)));
            Assert.NotEmpty(InvestigatorAgent.ToolNamesFor(kind));
        }
    }

    /// <summary>A model that never answers: waits until it is cancelled.</summary>
    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
