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
/// The Phase 3 workflow: alert -> triage -> investigate -> diagnose. One fake model scripts both agents in call order
/// (triage first, then the investigator); the tests check the graph: which nodes ran, in which order, and what came out.
/// </summary>
public sealed class InvestigationWorkflowTests
{
    internal static readonly Alert OrdersErrors = new(
        "orders-api", "error_rate", "orders-api error rate above 5% for 2 minutes", new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero));

    internal const string TriageJson = """
        { "hypotheses": [ { "kind": "Dependencies", "service": "catalog-api", "statement": "catalog-api returns errors to orders-api." } ] }
        """;

    internal const string DiagnosisJson = """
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

    internal static AIAgent CreateInvestigator(FakeChatClient chat) =>
        OnCallAssistant.Create(
            chat,
            new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System),
            new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions())));

    [Fact]
    public async Task Runs_triage_then_investigate_then_diagnose_and_returns_the_typed_diagnosis()
    {
        var chat = new FakeChatClient().EnqueueText(TriageJson).EnqueueText(DiagnosisJson);
        var completed = new List<string>();

        var diagnosis = await InvestigationWorkflow.RunAsync(
            TriageAgent.Create(chat), CreateInvestigator(chat), OrdersErrors,
            evt => { if (evt is ExecutorCompletedEvent done) { completed.Add(done.ExecutorId); } }, Ct);

        Assert.Equal([TriageExecutor.ExecutorId, InvestigateExecutor.ExecutorId, DiagnoseExecutor.ExecutorId], completed);
        Assert.Equal("catalog-api", diagnosis.RootCauseService);
        Assert.Equal(RootCauseCategory.ApplicationError, diagnosis.Category);
    }

    [Fact]
    public async Task Calls_the_model_twice_first_for_triage_then_for_the_investigation()
    {
        var chat = new FakeChatClient().EnqueueText(TriageJson).EnqueueText(DiagnosisJson);

        await InvestigationWorkflow.RunAsync(TriageAgent.Create(chat), CreateInvestigator(chat), OrdersErrors, cancellationToken: Ct);

        Assert.Equal(2, chat.Requests.Count);
        // Triage has no tools; the investigator has them.
        Assert.Empty(chat.Options[0]?.Tools ?? []);
        Assert.NotEmpty(chat.Options[1]?.Tools ?? []);
        Assert.Contains(chat.Requests[1], m => m.Text.Contains(OrdersErrors.Description, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_triage_node_hands_cleaned_hypotheses_to_the_next_node()
    {
        var chat = new FakeChatClient().EnqueueText(TriageJson).EnqueueText(DiagnosisJson);
        Triage? triaged = null;

        await InvestigationWorkflow.RunAsync(
            TriageAgent.Create(chat), CreateInvestigator(chat), OrdersErrors,
            evt => { if (evt is ExecutorCompletedEvent { ExecutorId: TriageExecutor.ExecutorId } done) { triaged = done.Data as Triage; } }, Ct);

        var hypothesis = Assert.Single(Assert.IsType<Triage>(triaged).Hypotheses);
        Assert.Equal(InvestigatorKind.Dependencies, hypothesis.Kind);
        Assert.Equal("catalog-api", hypothesis.Service);
    }

    [Fact]
    public async Task A_failure_inside_a_node_surfaces_as_an_exception_naming_the_node()
    {
        // Triage answers; the investigator's call finds no scripted response and the fake model throws.
        var chat = new FakeChatClient().EnqueueText(TriageJson);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvestigationWorkflow.RunAsync(TriageAgent.Create(chat), CreateInvestigator(chat), OrdersErrors, cancellationToken: Ct));

        Assert.Contains(InvestigateExecutor.ExecutorId, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_triage_answer_that_is_not_JSON_fails_the_triage_node()
    {
        var chat = new FakeChatClient().EnqueueText("I think it is the catalog.");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvestigationWorkflow.RunAsync(TriageAgent.Create(chat), CreateInvestigator(chat), OrdersErrors, cancellationToken: Ct));

        Assert.Contains(TriageExecutor.ExecutorId, ex.Message, StringComparison.Ordinal);
    }
}
