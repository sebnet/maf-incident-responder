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
/// One investigator of the fan-out: takes the whole <see cref="Triage"/>, looks at the hypotheses of its own kind and
/// ALWAYS answers with exactly one <see cref="Finding"/>. The rules that follow from the fan-in barrier:
/// - nothing to check: answers Skipped, without calling the model (a silent branch would make the barrier deliver nothing);
/// - too slow: answers Inconclusive after <paramref name="timeout"/>, so a stuck investigator cannot block the others;
/// - the model fails or answers garbage: Inconclusive with the reason, so one broken branch cannot destroy the rest.
/// Only the caller's own cancellation is allowed to stop it with an exception.
/// </summary>
public sealed class InvestigatorExecutor(InvestigatorKind kind, AIAgent agent, TimeSpan timeout)
    : Executor<Triage, Finding>(IdFor(kind))
{
    public static string IdFor(InvestigatorKind kind) => $"investigate-{kind.ToString().ToLowerInvariant()}";

    public override async ValueTask<Finding> HandleAsync(Triage message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var mine = message.Hypotheses.Where(h => h.Kind == kind).ToList();
        if (mine.Count == 0)
        {
            return Answer(message, FindingStatus.Skipped, $"No {kind} hypothesis: nothing was checked.");
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var response = await InvestigatorAgent.InvestigateAsync(agent, message.Alert, mine, timeoutSource.Token);
            var report = response.Result; // deserializes here: an answer that is not valid JSON throws and is handled below
            return Answer(
                message,
                report.Verdict switch
                {
                    Verdict.Confirmed => FindingStatus.Confirmed,
                    Verdict.RuledOut => FindingStatus.RuledOut,
                    _ => FindingStatus.Inconclusive,
                },
                report.Summary,
                report.Evidence ?? [],
                response.Usage?.InputTokenCount ?? 0,
                response.Usage?.OutputTokenCount ?? 0);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Answer(message, FindingStatus.Inconclusive, $"Timed out after {timeout.TotalSeconds:N0} s without an answer.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Answer(message, FindingStatus.Inconclusive, $"The investigation failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private Finding Answer(Triage message, FindingStatus status, string summary, IReadOnlyList<Evidence>? evidence = null, long inputTokens = 0, long outputTokens = 0) =>
        new(message.Alert, kind, status, summary, evidence ?? [], inputTokens, outputTokens);
}

/// <summary>
/// The fan-in: collects the findings of all investigators and turns them into the final diagnosis. The barrier calls
/// <see cref="HandleAsync"/> once per finding, in no guaranteed order, and then <c>OnMessageDeliveryFinishedAsync</c> once
/// (Concurrent sample). It keeps state while the findings arrive, so one instance must serve one run: the workflow is
/// built per run (see <see cref="InvestigationWorkflow"/>).
/// An aggregator failure is not swallowed: unlike an investigator, nothing is left to fall back on. Because the model
/// call runs in that finished-hook and not in a message handler, a failure reaches the caller as a WorkflowErrorEvent
/// (with the original exception), not as an ExecutorFailedEvent of this node.
/// </summary>
[YieldsOutput(typeof(Diagnosis))]
public sealed class AggregateExecutor(AIAgent agent) : Executor<Finding>(ExecutorId)
{
    public const string ExecutorId = "aggregate";

    private readonly Dictionary<InvestigatorKind, Finding> _findings = [];

    public override ValueTask HandleAsync(Finding message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        _findings[message.Kind] = message; // keyed by kind: the order they arrive in does not matter
        return ValueTask.CompletedTask;
    }

    protected override async ValueTask OnMessageDeliveryFinishedAsync(IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (_findings.Count == 0)
        {
            return;
        }

        var findings = _findings.Values.ToList();
        _findings.Clear();

        var response = await AggregatorAgent.SummarizeAsync(agent, findings[0].Alert, findings, cancellationToken);
        await context.YieldOutputAsync(response.Result, cancellationToken);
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
