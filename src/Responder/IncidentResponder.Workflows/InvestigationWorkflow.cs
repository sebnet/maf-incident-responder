using IncidentResponder.Core;
using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Workflows;

/// <summary>
/// Phase 3: the investigation as a graph with a fan-out and a fan-in.
/// <code>
///                       ┌─> [investigate-application]  ─┐
/// Alert -> [triage] ────┤                               ├─(barrier)─> [aggregate] -> Diagnosis (workflow output)
///                       └─> [investigate-dependencies] ─┘
/// </code>
/// Triage sends the same <see cref="Triage"/> to every investigator; each looks at the hypotheses of its own kind and
/// always answers with one <see cref="Finding"/>, so the barrier always opens.
/// </summary>
public static class InvestigationWorkflow
{
    /// <summary>Per investigator. A real run takes tens of seconds (a few model round trips with tools).</summary>
    public static readonly TimeSpan DefaultInvestigatorTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Builds a workflow for ONE run. The aggregate node keeps state while the findings arrive, so a workflow (and its
    /// executors) must not be shared between runs.
    /// </summary>
    public static Workflow Build(InvestigationAgents agents, TimeSpan? investigatorTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(agents);

        var triage = new TriageExecutor(agents.Triage);
        var investigators = Investigators.Available
            .Select(kind => new InvestigatorExecutor(kind, agents.InvestigatorsByKind[kind], investigatorTimeout ?? DefaultInvestigatorTimeout))
            .ToList();
        var aggregate = new AggregateExecutor(agents.Aggregator);

        return new WorkflowBuilder(triage)
            .AddFanOutEdge(triage, investigators.Select(i => (ExecutorBinding)i))
            .AddFanInBarrierEdge(investigators.Select(i => (ExecutorBinding)i), aggregate)
            .WithOutputFrom(aggregate)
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

        var workflow = Build(agents, investigatorTimeout);
        await using StreamingRun run = await InProcessExecution.RunStreamingAsync(workflow, alert, cancellationToken: cancellationToken);

        Diagnosis? diagnosis = null;
        await foreach (var evt in run.WatchStreamAsync(cancellationToken))
        {
            onEvent?.Invoke(evt);

            switch (evt)
            {
                case WorkflowOutputEvent output when output.Is<Diagnosis>(out var result):
                    diagnosis = result;
                    break;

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
        return diagnosis ?? throw new InvalidOperationException("The workflow finished without producing a diagnosis.");
    }
}
