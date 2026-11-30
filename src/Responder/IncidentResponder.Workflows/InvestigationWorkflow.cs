using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Workflows;

/// <summary>
/// Phase 3: the investigation as a graph.
/// <code>
/// Alert -> [triage: LLM + code] -> Triage -> [investigate] -> Investigation -> [diagnose] -> Diagnosis (workflow output)
/// </code>
/// </summary>
public static class InvestigationWorkflow
{
    /// <param name="triageAgent">The triage model, see <see cref="TriageAgent.Create"/>. A separate agent: no tools, its own prompt.</param>
    /// <param name="investigatorAgent">The Phase 1 agent, with the telemetry tools.</param>
    public static Workflow Build(AIAgent triageAgent, AIAgent investigatorAgent)
    {
        ArgumentNullException.ThrowIfNull(triageAgent);
        ArgumentNullException.ThrowIfNull(investigatorAgent);

        var triage = new TriageExecutor(triageAgent);
        var investigate = new InvestigateExecutor(investigatorAgent);
        var diagnose = new DiagnoseExecutor();

        return new WorkflowBuilder(triage)
            .AddEdge(triage, investigate)
            .AddEdge(investigate, diagnose)
            .WithOutputFrom(diagnose)
            .Build();
    }

    /// <summary>
    /// Runs the workflow for an alert and returns its diagnosis.
    /// </summary>
    /// <param name="onEvent">Called for every workflow event as it happens (streaming): what the CLI prints.</param>
    public static async Task<Diagnosis> RunAsync(AIAgent triageAgent, AIAgent investigatorAgent, Alert alert, Action<WorkflowEvent>? onEvent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);

        var workflow = Build(triageAgent, investigatorAgent);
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

                // An executor that throws surfaces as an event, not as an exception from this loop: turn it into one.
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
