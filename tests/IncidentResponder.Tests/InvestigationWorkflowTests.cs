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
/// The Phase 3 graph: alert -> triage -> (investigate-application | investigate-dependencies) -> aggregate -> Diagnosis.
/// Every agent gets its own fake model: the investigators run in parallel, so one shared queue would not give a
/// deterministic order. The tests check the graph (who ran, who was skipped, what reached the aggregator).
/// </summary>
public sealed class InvestigationWorkflowTests
{
    internal static readonly Alert OrdersErrors = new(
        "orders-api", "error_rate", "orders-api error rate above 5% for 2 minutes", new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero));

    // Only a Dependencies hypothesis: the Application investigator has nothing to check.
    internal const string TriageJson = """
        { "hypotheses": [ { "kind": "Dependencies", "service": "catalog-api", "statement": "catalog-api returns errors to orders-api." } ] }
        """;

    internal const string TriageBothJson = """
        {
          "hypotheses": [
            { "kind": "Dependencies", "service": "catalog-api", "statement": "catalog-api returns errors to orders-api." },
            { "kind": "Application", "service": "orders-api", "statement": "orders-api throws while handling orders." }
          ]
        }
        """;

    internal const string ReportJson = """
        {
          "verdict": "Confirmed",
          "summary": "catalog-api logs 155 x InvalidOperationException: Cannot read item price.",
          "evidence": [ { "source": "logs:catalog-api", "summary": "155 InvalidOperationException: Cannot read item price" } ]
        }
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

    private static InvestigationAgents Agents(IChatClient triage, IChatClient application, IChatClient dependencies, IChatClient aggregator)
    {
        var tools = new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System).AsAITools();
        var middleware = new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions()));
        return new InvestigationAgents(
            TriageAgent.Create(triage),
            new Dictionary<InvestigatorKind, AIAgent>
            {
                [InvestigatorKind.Application] = InvestigatorAgent.Create(application, tools, middleware, InvestigatorKind.Application),
                [InvestigatorKind.Dependencies] = InvestigatorAgent.Create(dependencies, tools, middleware, InvestigatorKind.Dependencies),
            },
            AggregatorAgent.Create(aggregator));
    }

    private static string AggregatorPrompt(FakeChatClient aggregator) =>
        Assert.Single(Assert.Single(aggregator.Requests), m => m.Role == ChatRole.User).Text;

    [Fact]
    public async Task Runs_triage_then_both_investigators_then_the_aggregate_and_returns_the_typed_diagnosis()
    {
        var agents = Agents(
            new FakeChatClient().EnqueueText(TriageBothJson),
            new FakeChatClient().EnqueueText(ReportJson),
            new FakeChatClient().EnqueueText(ReportJson),
            new FakeChatClient().EnqueueText(DiagnosisJson));
        var completed = new List<string>();

        var diagnosis = await InvestigationWorkflow.RunAsync(
            agents, OrdersErrors, evt => { if (evt is ExecutorCompletedEvent done) { completed.Add(done.ExecutorId); } }, cancellationToken: Ct);

        Assert.Equal(TriageExecutor.ExecutorId, completed[0]);
        Assert.Equal(AggregateExecutor.ExecutorId, completed[^1]);
        Assert.Equal(
            [AggregateExecutor.ExecutorId, InvestigatorExecutor.IdFor(InvestigatorKind.Application), InvestigatorExecutor.IdFor(InvestigatorKind.Dependencies), TriageExecutor.ExecutorId],
            completed.Distinct().Order()); // the order between the two investigators is not defined: they run in parallel
        Assert.Equal("catalog-api", diagnosis.RootCauseService);
        Assert.Equal(RootCauseCategory.ApplicationError, diagnosis.Category);
    }

    [Fact]
    public async Task An_investigator_without_a_hypothesis_does_not_call_the_model_and_the_aggregator_is_told_it_was_skipped()
    {
        var application = new FakeChatClient(); // nothing scripted: a call would throw
        var dependencies = new FakeChatClient().EnqueueText(ReportJson);
        var aggregator = new FakeChatClient().EnqueueText(DiagnosisJson);

        await InvestigationWorkflow.RunAsync(
            Agents(new FakeChatClient().EnqueueText(TriageJson), application, dependencies, aggregator), OrdersErrors, cancellationToken: Ct);

        Assert.Empty(application.Requests);
        Assert.Single(dependencies.Requests);
        var prompt = AggregatorPrompt(aggregator);
        Assert.Contains("Application [Skipped]", prompt, StringComparison.Ordinal);
        Assert.Contains("Dependencies [Confirmed]", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_findings_reach_the_aggregator_when_triage_proposes_both_kinds()
    {
        var aggregator = new FakeChatClient().EnqueueText(DiagnosisJson);

        await InvestigationWorkflow.RunAsync(
            Agents(
                new FakeChatClient().EnqueueText(TriageBothJson),
                new FakeChatClient().EnqueueText(ReportJson),
                new FakeChatClient().EnqueueText(ReportJson),
                aggregator),
            OrdersErrors, cancellationToken: Ct);

        var prompt = AggregatorPrompt(aggregator);
        Assert.Contains("Application [Confirmed]", prompt, StringComparison.Ordinal);
        Assert.Contains("Dependencies [Confirmed]", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stuck_investigator_does_not_block_the_diagnosis_and_is_reported_as_inconclusive()
    {
        var aggregator = new FakeChatClient().EnqueueText(DiagnosisJson);

        var diagnosis = await InvestigationWorkflow.RunAsync(
            Agents(
                new FakeChatClient().EnqueueText(TriageBothJson),
                new FakeChatClient().EnqueueText(ReportJson),
                new HangingChatClient(),
                aggregator),
            OrdersErrors, investigatorTimeout: TimeSpan.FromMilliseconds(300), cancellationToken: Ct);

        Assert.Equal("catalog-api", diagnosis.RootCauseService); // the run finished: the barrier opened
        var prompt = AggregatorPrompt(aggregator);
        Assert.Contains("Application [Confirmed]", prompt, StringComparison.Ordinal); // the other investigator's work was not lost
        Assert.Contains("Dependencies [Inconclusive]", prompt, StringComparison.Ordinal);
        Assert.Contains("Timed out", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_triage_node_hands_the_cleaned_hypotheses_to_the_investigators()
    {
        Triage? triaged = null;

        await InvestigationWorkflow.RunAsync(
            Agents(
                new FakeChatClient().EnqueueText(TriageJson),
                new FakeChatClient(),
                new FakeChatClient().EnqueueText(ReportJson),
                new FakeChatClient().EnqueueText(DiagnosisJson)),
            OrdersErrors,
            evt => { if (evt is ExecutorCompletedEvent { ExecutorId: TriageExecutor.ExecutorId } done) { triaged = done.Data as Triage; } },
            cancellationToken: Ct);

        var hypothesis = Assert.Single(Assert.IsType<Triage>(triaged).Hypotheses);
        Assert.Equal((InvestigatorKind.Dependencies, "catalog-api"), (hypothesis.Kind, hypothesis.Service));
    }

    [Fact]
    public async Task A_triage_answer_that_is_not_JSON_fails_the_triage_node_and_nothing_else_runs()
    {
        var application = new FakeChatClient();
        var dependencies = new FakeChatClient();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvestigationWorkflow.RunAsync(
            Agents(new FakeChatClient().EnqueueText("I think it is the catalog."), application, dependencies, new FakeChatClient()),
            OrdersErrors, cancellationToken: Ct));

        Assert.Contains(TriageExecutor.ExecutorId, ex.Message, StringComparison.Ordinal);
        Assert.Empty(application.Requests);
        Assert.Empty(dependencies.Requests);
    }

    [Fact]
    public async Task A_failing_aggregator_fails_the_run_with_the_original_error()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => InvestigationWorkflow.RunAsync(
            Agents(
                new FakeChatClient().EnqueueText(TriageJson),
                new FakeChatClient(),
                new FakeChatClient().EnqueueText(ReportJson),
                new FakeChatClient()), // nothing scripted: the aggregator's model call throws
            OrdersErrors, cancellationToken: Ct));

        Assert.Contains("no scripted response", ex.InnerException?.Message, StringComparison.Ordinal);
    }
}
