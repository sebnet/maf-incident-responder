using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>
/// The remediation tail of the graph: diagnosis -> propose -> approval port -> gate -> execute. The model is scripted, the
/// system is a stub probe, the human is a callback and the clock only moves when a test moves it. The tests that matter
/// most are the ones where the executor is never called: rejection, expiry and drift.
/// </summary>
public sealed class RemediationWorkflowTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private const string ClearFaultJson = """
        {
          "action": "ClearFault",
          "target": "catalog-api",
          "risk": "A model-written risk that the gate does not trust.",
          "rationale": "The errors come from an active fault in catalog-api."
        }
        """;

    private const string NoActionJson = """
        { "action": null, "target": "catalog-api", "risk": "none", "rationale": "No allowed action repairs bad data." }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Scenario
    {
        public ManualTimeProvider Clock { get; } = new(Start);

        public StubRemediationProbe Probe { get; } = new StubRemediationProbe().With("fault-active", "catalog-api", "true");

        public RecordingRemediationExecutor Executor { get; init; } = new();

        public FakeChatClient RemediationModel { get; init; } = new FakeChatClient().EnqueueText(ClearFaultJson);

        public List<RemediationProposal> Proposals { get; } = [];

        public RemediationSettings Settings => new(Probe, Executor, Clock, Ttl);

        public async Task<IncidentResult> RunAsync(Func<RemediationProposal, Task<ApprovalDecision>> human)
        {
            var tools = new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System).AsAITools();
            var middleware = new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions()));
            var agents = new InvestigationAgents(
                TriageAgent.Create(new FakeChatClient().EnqueueText(InvestigationWorkflowTests.TriageJson)),
                new Dictionary<InvestigatorKind, AIAgent>
                {
                    [InvestigatorKind.Application] = InvestigatorAgent.Create(new FakeChatClient(), tools, middleware, InvestigatorKind.Application),
                    [InvestigatorKind.Dependencies] = InvestigatorAgent.Create(
                        new FakeChatClient().EnqueueText(InvestigationWorkflowTests.ReportJson), tools, middleware, InvestigatorKind.Dependencies),
                },
                AggregatorAgent.Create(new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson)),
                RemediationAgent.Create(RemediationModel));

            return await InvestigationWorkflow.RunWithRemediationAsync(
                agents,
                InvestigationWorkflowTests.OrdersErrors,
                Settings,
                (proposal, _) =>
                {
                    Proposals.Add(proposal);
                    return human(proposal);
                },
                cancellationToken: Ct);
        }
    }

    private static Task<ApprovalDecision> Approve(RemediationProposal _) => Task.FromResult(new ApprovalDecision(ApprovalChoice.Approve));

    // ---- the way through ----

    [Fact]
    public async Task An_approved_proposal_runs_the_action_and_the_outcome_says_so()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(Approve);

        Assert.Equal("catalog-api", result.Diagnosis.RootCauseService);
        Assert.Equal(RemediationStatus.Executed, result.Remediation.Status);
        Assert.Equal([(RemediationAction.ClearFault, "catalog-api")], scenario.Executor.Calls);
        Assert.Equal("ClearFault ran on catalog-api.", result.Remediation.Detail);
    }

    [Fact]
    public async Task The_human_is_shown_the_proposal_with_what_was_read_from_the_system_and_an_expiry()
    {
        var scenario = new Scenario();

        await scenario.RunAsync(Approve);

        var proposal = Assert.Single(scenario.Proposals);
        Assert.Equal(Start + Ttl, proposal.ExpiresAt);
        Assert.Equal([new Precondition("fault-active", "catalog-api", "true")], proposal.Preconditions); // read by code, not written by the model
    }

    [Fact]
    public async Task The_workflow_waits_for_the_human_before_anything_runs()
    {
        var scenario = new Scenario();
        int callsWhenAsked = -1;

        await scenario.RunAsync(_ =>
        {
            callsWhenAsked = scenario.Executor.Calls.Count;
            return Approve(_);
        });

        Assert.Equal(0, callsWhenAsked);
    }

    [Fact]
    public async Task Modify_runs_the_other_action()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(_ => Task.FromResult(new ApprovalDecision(ApprovalChoice.Modify, RemediationAction.RestartService)));

        Assert.Equal(RemediationStatus.Executed, result.Remediation.Status);
        Assert.Equal([(RemediationAction.RestartService, "catalog-api")], scenario.Executor.Calls);
        Assert.Equal(RemediationAction.RestartService, result.Remediation.Proposal!.Action);
    }

    // ---- nothing runs ----

    [Fact]
    public async Task A_rejection_runs_nothing()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(_ => Task.FromResult(new ApprovalDecision(ApprovalChoice.Reject, Comment: "wrong fix")));

        Assert.Equal(RemediationStatus.Rejected, result.Remediation.Status);
        Assert.Empty(scenario.Executor.Calls);
        Assert.Contains("wrong fix", result.Remediation.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approval_that_arrives_after_the_expiry_runs_nothing_even_though_nothing_else_changed()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(proposal =>
        {
            scenario.Clock.Advance(Ttl + TimeSpan.FromMinutes(1)); // the human walked away
            return Approve(proposal);
        });

        Assert.Equal(RemediationStatus.Expired, result.Remediation.Status);
        Assert.Empty(scenario.Executor.Calls);
        Assert.Equal("catalog-api", result.Diagnosis.RootCauseService); // the diagnosis is not lost
    }

    [Fact]
    public async Task An_approval_after_the_world_changed_runs_nothing_even_inside_the_window()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(proposal =>
        {
            scenario.Clock.Advance(TimeSpan.FromMinutes(2));
            scenario.Probe.With("fault-active", "catalog-api", "false"); // someone cleared it by hand
            return Approve(proposal);
        });

        Assert.Equal(RemediationStatus.Drifted, result.Remediation.Status);
        Assert.Empty(scenario.Executor.Calls);
    }

    [Fact]
    public async Task A_probe_that_goes_down_while_the_human_decides_runs_nothing()
    {
        var scenario = new Scenario();

        var result = await scenario.RunAsync(proposal =>
        {
            scenario.Probe.Failing("fault-active", "catalog-api");
            return Approve(proposal);
        });

        Assert.Equal(RemediationStatus.Drifted, result.Remediation.Status);
        Assert.Empty(scenario.Executor.Calls);
    }

    // ---- no proposal at all ----

    [Fact]
    public async Task When_the_model_suggests_no_action_nobody_is_asked_and_nothing_runs()
    {
        var scenario = new Scenario { RemediationModel = new FakeChatClient().EnqueueText(NoActionJson) };

        var result = await scenario.RunAsync(Approve);

        Assert.Equal(RemediationStatus.NoActionProposed, result.Remediation.Status);
        Assert.Empty(scenario.Proposals); // the port was never reached
        Assert.Empty(scenario.Executor.Calls);
    }

    [Fact]
    public async Task When_the_signal_cannot_be_read_when_proposing_there_is_no_proposal()
    {
        var scenario = new Scenario();
        scenario.Probe.Failing("fault-active", "catalog-api");

        var result = await scenario.RunAsync(Approve);

        Assert.Equal(RemediationStatus.NoActionProposed, result.Remediation.Status);
        Assert.Contains("precondition", result.Remediation.Detail, StringComparison.Ordinal);
        Assert.Empty(scenario.Proposals);
    }

    [Fact]
    public async Task A_model_answer_that_is_not_JSON_ends_in_no_action_and_the_diagnosis_survives()
    {
        var scenario = new Scenario { RemediationModel = new FakeChatClient().EnqueueText("I would restart it.") };

        var result = await scenario.RunAsync(Approve);

        Assert.Equal(RemediationStatus.NoActionProposed, result.Remediation.Status);
        Assert.Contains("remediation step failed", result.Remediation.Detail, StringComparison.Ordinal);
        Assert.Equal("catalog-api", result.Diagnosis.RootCauseService);
        Assert.Empty(scenario.Executor.Calls);
    }

    [Fact]
    public async Task A_suggestion_for_the_service_that_only_shows_the_symptom_is_refused()
    {
        var scenario = new Scenario { RemediationModel = new FakeChatClient().EnqueueText(ClearFaultJson.Replace("catalog-api\",", "orders-api\",", StringComparison.Ordinal)) };

        var result = await scenario.RunAsync(Approve);

        Assert.Equal(RemediationStatus.NoActionProposed, result.Remediation.Status);
        Assert.Contains("root cause", result.Remediation.Detail, StringComparison.Ordinal);
        Assert.Empty(scenario.Executor.Calls);
    }

    // ---- after the human said yes ----

    [Fact]
    public async Task An_action_that_fails_after_approval_is_reported_as_failed_not_as_a_fix()
    {
        var scenario = new Scenario { Executor = new RecordingRemediationExecutor { Failure = new InvalidOperationException("container not found") } };

        var result = await scenario.RunAsync(Approve);

        Assert.Equal(RemediationStatus.Failed, result.Remediation.Status);
        Assert.Contains("container not found", result.Remediation.Detail, StringComparison.Ordinal);
        Assert.Contains("not known", result.Remediation.Detail, StringComparison.Ordinal);
    }

    // ---- what the model is sent ----

    [Fact]
    public async Task The_remediation_model_gets_the_diagnosis_and_no_tools_and_is_told_which_actions_exist()
    {
        var scenario = new Scenario();

        await scenario.RunAsync(Approve);

        var user = Assert.Single(Assert.Single(scenario.RemediationModel.Requests), m => m.Role == ChatRole.User);
        Assert.Contains("Root cause service: catalog-api", user.Text, StringComparison.Ordinal);
        Assert.Empty(scenario.RemediationModel.Options[0]?.Tools ?? []);
        foreach (var action in Enum.GetValues<RemediationAction>())
        {
            Assert.Contains(action.ToString(), RemediationAgent.Instructions, StringComparison.Ordinal);
        }
    }
}
