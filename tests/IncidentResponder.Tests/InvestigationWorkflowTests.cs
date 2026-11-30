using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>
/// The Phase 3 workflow: alert -> triage -> investigate -> diagnose. The fake model scripts the one agent inside the
/// investigate node; the tests check the graph: which nodes ran, in which order, and what came out.
/// </summary>
public sealed class InvestigationWorkflowTests
{
    private static readonly Alert OrdersErrors = new(
        "orders-api", "error_rate", "orders-api error rate above 5% for 2 minutes", new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero));

    private const string DiagnosisJson = """
        {
          "rootCauseService": "catalog-api",
          "category": "ApplicationError",
          "rootCause": "catalog-api throws InvalidOperationException reading item prices ('NaN').",
          "confidence": 0.9,
          "evidence": [ { "source": "logs:catalog-api", "summary": "155 InvalidOperationException: Cannot read item price" } ],
          "suggestedActions": [ "Repair the catalog data" ]
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AIAgent CreateAgent(FakeChatClient chat) =>
        OnCallAssistant.Create(
            chat,
            new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System),
            new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions())));

    [Fact]
    public async Task Runs_triage_then_investigate_then_diagnose_and_returns_the_typed_diagnosis()
    {
        var chat = new FakeChatClient().EnqueueText(DiagnosisJson);
        var completed = new List<string>();

        var diagnosis = await InvestigationWorkflow.RunAsync(
            CreateAgent(chat), OrdersErrors, evt => { if (evt is ExecutorCompletedEvent done) { completed.Add(done.ExecutorId); } }, Ct);

        Assert.Equal([TriageExecutor.ExecutorId, InvestigateExecutor.ExecutorId, DiagnoseExecutor.ExecutorId], completed);
        Assert.Equal("catalog-api", diagnosis.RootCauseService);
        Assert.Equal(RootCauseCategory.ApplicationError, diagnosis.Category);
    }

    [Fact]
    public async Task Calls_the_model_once_for_the_whole_workflow()
    {
        // Triage is deterministic for now: the only model call is the agent inside the investigate node.
        var chat = new FakeChatClient().EnqueueText(DiagnosisJson);

        await InvestigationWorkflow.RunAsync(CreateAgent(chat), OrdersErrors, cancellationToken: Ct);

        Assert.Single(chat.Requests);
        Assert.Contains(chat.Requests[0], m => m.Text.Contains(OrdersErrors.Description, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failure_inside_a_node_surfaces_as_an_exception_naming_the_node()
    {
        // No scripted response: the fake model throws when the investigate node's agent calls it.
        var chat = new FakeChatClient();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvestigationWorkflow.RunAsync(CreateAgent(chat), OrdersErrors, cancellationToken: Ct));

        Assert.Contains(InvestigateExecutor.ExecutorId, ex.Message, StringComparison.Ordinal);
    }
}
