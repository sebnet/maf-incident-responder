using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Workflows;

// Executors are the nodes of the graph. HandleAsync's return value is the message sent along the outgoing edge.
// See _StartHere/01_Streaming (executors and edges) and Agents/CustomAgentExecutors (an executor that owns an agent).

/// <summary>
/// Alert in, hypotheses out. The model proposes (<see cref="TriageAgent"/>, no tools, structured output) and plain code
/// cleans (<see cref="TriageValidator"/>). An answer that is not valid JSON fails the node loudly, like the Diagnosis does.
/// </summary>
public sealed class TriageExecutor(AIAgent agent) : Executor<Alert, Triage>(ExecutorId)
{
    public const string ExecutorId = "triage";

    public override async ValueTask<Triage> HandleAsync(Alert message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var response = await TriageAgent.ProposeAsync(agent, message, cancellationToken);

        return new Triage(message, TriageValidator.Clean(message, response.Result.Hypotheses));
    }
}

/// <summary>
/// Triage in, investigation out. The node owns the Phase 1 agent (tools, middleware, OpenTelemetry) and calls it
/// with structured output, so what leaves the node is a typed <see cref="Diagnosis"/>, not chat text.
/// </summary>
public sealed class InvestigateExecutor(AIAgent agent) : Executor<Triage, Investigation>(ExecutorId)
{
    public const string ExecutorId = "investigate";

    public override async ValueTask<Investigation> HandleAsync(Triage message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // The agent still gets only the alert: the hypotheses are not in the prompt yet. Changing the prompt is a
        // separate commit, so that an eval difference can be attributed (AGENTS.md section 6.7).
        // TODO(F3): the fan-out task turns each hypothesis into one investigator's work.
        var response = await OnCallAssistant.DiagnoseAsync(agent, message.Alert, cancellationToken);

        return new Investigation(
            message.Alert,
            response.Result,
            response.Usage?.InputTokenCount ?? 0,
            response.Usage?.OutputTokenCount ?? 0);
    }
}

/// <summary>
/// Investigation in, final diagnosis out. A pass-through for now. Returning the value makes it the workflow's output
/// (the builder marks this node with WithOutputFrom).
/// </summary>
public sealed class DiagnoseExecutor() : Executor<Investigation, Diagnosis>(ExecutorId)
{
    public const string ExecutorId = "diagnose";

    public override ValueTask<Diagnosis> HandleAsync(Investigation message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        // TODO(F3): this is where the aggregator will rank the evidence of the parallel investigators.
        return ValueTask.FromResult(message.Diagnosis);
    }
}
