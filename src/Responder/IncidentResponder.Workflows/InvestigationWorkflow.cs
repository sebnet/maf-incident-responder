using IncidentResponder.Core;
using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Workflows;

/// <summary>What a run with a remediation step produces: the diagnosis, and how the remediation ended.</summary>
public sealed record IncidentResult(Diagnosis Diagnosis, RemediationOutcome Remediation);

/// <summary>
/// Phase 3: the investigation as a graph with a fan-out and a fan-in, and optionally a remediation tail that waits for a human.
/// <code>
///                       ┌─> [investigate-application]  ─┐
/// Alert -> [triage] ────┤                               ├─(barrier)─> [aggregate] -> Diagnosis (workflow output)
///                       └─> [investigate-dependencies] ─┘                  │
///                                                              only when built with remediation settings:
///                                                                          ▼
///                                      [propose-remediation] ─> (approve-remediation port) ─> [gate] ─> [execute-remediation]
///                                              │                                                │               │
///                                         NoActionProposed                              Rejected / Expired / Drifted    Executed / Failed
///                                                                                       (every one is a RemediationOutcome output)
/// </code>
/// Triage sends the same <see cref="Triage"/> to every investigator; each looks at the hypotheses of its own kind and
/// always answers with one <see cref="Finding"/>, so the barrier always opens.
/// </summary>
public static class InvestigationWorkflow
{
    /// <summary>Per investigator. A real run takes tens of seconds (a few model round trips with tools).</summary>
    public static readonly TimeSpan DefaultInvestigatorTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The id of the approval port: the node the workflow waits at until a human answers.</summary>
    public const string ApprovalPortId = "approve-remediation";

    /// <summary>
    /// Builds a workflow for ONE run. The aggregate node keeps state while the findings arrive, so a workflow (and its
    /// executors) must not be shared between runs.
    /// </summary>
    /// <param name="remediation">When given, the graph continues after the diagnosis with the remediation tail. When null, it ends there.</param>
    public static Workflow Build(InvestigationAgents agents, TimeSpan? investigatorTimeout = null, RemediationSettings? remediation = null)
    {
        ArgumentNullException.ThrowIfNull(agents);

        var triage = new TriageExecutor(agents.Triage);
        var investigators = Investigators.Available
            .Select(kind => new InvestigatorExecutor(kind, agents.InvestigatorsByKind[kind], investigatorTimeout ?? DefaultInvestigatorTimeout))
            .ToList();
        var aggregate = new AggregateExecutor(agents.Aggregator);

        var builder = new WorkflowBuilder(triage)
            .AddFanOutEdge(triage, investigators.Select(i => (ExecutorBinding)i))
            .AddFanInBarrierEdge(investigators.Select(i => (ExecutorBinding)i), aggregate);

        if (remediation is null)
        {
            return builder.WithOutputFrom(aggregate).Build();
        }

        var propose = new ProposeExecutor(
            agents.Remediation ?? throw new ArgumentException("The agents have no remediation agent.", nameof(agents)), remediation);
        var approvalPort = RequestPort.Create<RemediationProposal, ApprovalDecision>(ApprovalPortId);
        var gate = new GateExecutor(remediation);
        var execute = new ExecuteExecutor(remediation);

        return builder
            .AddEdge(aggregate, propose)
            .AddEdge(propose, approvalPort)
            .AddEdge(approvalPort, gate)
            .AddEdge(gate, execute)
            .WithOutputFrom(aggregate, propose, gate, execute)
            .Build();
    }

    /// <summary>
    /// Runs the workflow for an alert and returns its diagnosis.
    /// </summary>
    /// <param name="onEvent">Called for every workflow event as it happens (streaming): what the CLI prints.</param>
    public static async Task<Diagnosis> RunAsync(
        InvestigationAgents agents, Alert alert, Action<WorkflowEvent>? onEvent = null, TimeSpan? investigatorTimeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var (diagnosis, _) = await DriveAsync(Build(agents, investigatorTimeout), alert, onEvent, approve: null, cancellationToken);
        return diagnosis ?? throw new InvalidOperationException("The workflow finished without producing a diagnosis.");
    }

    /// <summary>
    /// Runs the workflow with the remediation tail. When the workflow reaches the approval port it waits for
    /// <paramref name="approve"/>: the human's answer to the proposal. Nothing that changes the system runs before it answers.
    /// </summary>
    public static async Task<IncidentResult> RunWithRemediationAsync(
        InvestigationAgents agents,
        Alert alert,
        RemediationSettings remediation,
        Func<RemediationProposal, CancellationToken, Task<ApprovalDecision>> approve,
        Action<WorkflowEvent>? onEvent = null,
        TimeSpan? investigatorTimeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(remediation);
        ArgumentNullException.ThrowIfNull(approve);

        var (diagnosis, outcome) = await DriveAsync(Build(agents, investigatorTimeout, remediation), alert, onEvent, approve, cancellationToken);
        return new IncidentResult(
            diagnosis ?? throw new InvalidOperationException("The workflow finished without producing a diagnosis."),
            outcome ?? throw new InvalidOperationException("The workflow finished without a remediation outcome."));
    }

    private static async Task<(Diagnosis? Diagnosis, RemediationOutcome? Outcome)> DriveAsync(
        Workflow workflow,
        Alert alert,
        Action<WorkflowEvent>? onEvent,
        Func<RemediationProposal, CancellationToken, Task<ApprovalDecision>>? approve,
        CancellationToken cancellationToken)
    {
        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(workflow, alert, cancellationToken: cancellationToken);

        Diagnosis? diagnosis = null;
        RemediationOutcome? outcome = null;
        await foreach (var evt in run.WatchStreamAsync(cancellationToken))
        {
            onEvent?.Invoke(evt);

            switch (evt)
            {
                case WorkflowOutputEvent output when output.Is<Diagnosis>(out var result):
                    diagnosis = result;
                    break;

                case WorkflowOutputEvent output when output.Is<RemediationOutcome>(out var result):
                    outcome = result;
                    break;

                // The workflow is waiting for a person. Ask, then hand the answer back: it resumes from the port.
                case RequestInfoEvent { Request: var request } when approve is not null && request.TryGetDataAs<RemediationProposal>(out var proposal):
                    var decision = await approve(proposal, cancellationToken);
                    await run.SendResponseAsync(request.CreateResponse(decision));
                    break;

                case RequestInfoEvent { Request: var unexpected }:
                    throw new NotSupportedException($"The workflow asked for something this caller cannot answer: {unexpected.PortInfo.RequestType}.");

                // A node that throws surfaces as an event, not as an exception from this loop: turn it into one.
                // A failure in the aggregate node's finished-hook arrives as WorkflowErrorEvent only (see AggregateExecutor).
                case ExecutorFailedEvent failed:
                    throw new InvalidOperationException($"Executor '{failed.ExecutorId}' failed.", failed.Data as Exception);

                case WorkflowErrorEvent error:
                    throw new InvalidOperationException("The workflow failed.", error.Exception);
            }
        }

        // Cancelling the token only ends the event stream; it does not stop the run. Say so instead of returning nothing.
        cancellationToken.ThrowIfCancellationRequested();
        return (diagnosis, outcome);
    }
}
