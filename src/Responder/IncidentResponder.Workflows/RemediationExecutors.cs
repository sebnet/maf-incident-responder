using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Workflows;

/// <summary>What the remediation step needs from outside the graph. Passed to the builder: without it, there is no remediation step.</summary>
/// <param name="Probe">Reads the system when a proposal is made and again right before it runs.</param>
/// <param name="Executor">The only thing that changes the system.</param>
/// <param name="Time">Injected so expiry can be asserted exactly.</param>
/// <param name="TimeToLive">How long a proposal stays valid, counted from when it is built.</param>
public sealed record RemediationSettings(IRemediationProbe Probe, IRemediationExecutor Executor, TimeProvider Time, TimeSpan TimeToLive);

/// <summary>Where the pending proposal waits while a human decides (shared state, see the SharedStates sample).</summary>
internal static class RemediationState
{
    public const string Scope = "remediation";
    public const string PendingKey = "pending";
}

/// <summary>
/// Diagnosis in; a proposal out to the approval port, or the end of the run when there is nothing to propose.
/// The model suggests, code decides (<see cref="RemediationValidator"/>) and code records what must still be true later
/// (the probe). A failing model call is not a failing run: the diagnosis is still the valuable part, so the run ends with
/// <see cref="RemediationStatus.NoActionProposed"/> and the reason.
/// </summary>
[SendsMessage(typeof(RemediationProposal))]
[YieldsOutput(typeof(RemediationOutcome))]
public sealed class ProposeExecutor(AIAgent agent, RemediationSettings settings) : Executor<Diagnosis>(ExecutorId)
{
    public const string ExecutorId = "propose-remediation";

    public override async ValueTask HandleAsync(Diagnosis message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        RemediationSuggestion? suggestion;
        try
        {
            suggestion = (await RemediationAgent.SuggestAsync(agent, message, cancellationToken)).Result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.YieldOutputAsync(NoAction(message, $"The remediation step failed: {ex.GetType().Name}: {ex.Message}"), cancellationToken);
            return;
        }

        var observed = await ObserveAsync(suggestion, cancellationToken);

        if (!RemediationValidator.TryBuild(message, suggestion, observed, settings.Time, settings.TimeToLive, out var proposal, out var reason))
        {
            await context.YieldOutputAsync(NoAction(message, reason), cancellationToken);
            return;
        }

        await context.QueueStateUpdateAsync(
            RemediationState.PendingKey, new PendingRemediation(message, proposal), scopeName: RemediationState.Scope, cancellationToken: cancellationToken);
        await context.SendMessageAsync(proposal, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Reads the signals the suggested action depends on. All or nothing: a signal that cannot be read means the proposal
    /// could not be rechecked later, so no precondition is recorded at all and the validator refuses it.
    /// </summary>
    private async Task<IReadOnlyList<Precondition>> ObserveAsync(RemediationSuggestion? suggestion, CancellationToken cancellationToken)
    {
        if (suggestion?.Action is not { } action || !Enum.IsDefined(action) || !ServiceMap.TryNormalize(suggestion.Target, out var target))
        {
            return [];
        }

        var observed = new List<Precondition>();
        foreach (var signal in RemediationCatalog.SignalsFor(action))
        {
            try
            {
                var value = await settings.Probe.ReadAsync(signal, target, cancellationToken);
                if (value is null)
                {
                    return [];
                }

                observed.Add(new Precondition(signal, target, value));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return [];
            }
        }

        return observed;
    }

    private static RemediationOutcome NoAction(Diagnosis diagnosis, string reason) =>
        new(diagnosis, RemediationStatus.NoActionProposed, null, reason);
}

/// <summary>
/// The answer of the human comes in; either a cleared proposal goes on to the executor or the run ends with the reason.
/// All the rules are in <see cref="RemediationGate"/>: this node only reads the pending proposal and routes the result.
/// </summary>
[SendsMessage(typeof(ClearedRemediation))]
[YieldsOutput(typeof(RemediationOutcome))]
public sealed class GateExecutor(RemediationSettings settings) : Executor<ApprovalDecision>(ExecutorId)
{
    public const string ExecutorId = "gate";

    public override async ValueTask HandleAsync(ApprovalDecision message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        var pending = await context.ReadStateAsync<PendingRemediation>(RemediationState.PendingKey, RemediationState.Scope, cancellationToken)
            ?? throw new InvalidOperationException("An approval arrived but no proposal is pending.");

        var result = await RemediationGate.EvaluateAsync(pending.Proposal, message, settings.Probe, settings.Time, cancellationToken);

        if (result.Cleared is { } cleared)
        {
            await context.SendMessageAsync(new ClearedRemediation(pending.Diagnosis, cleared, result.Detail), cancellationToken: cancellationToken);
        }
        else
        {
            await context.YieldOutputAsync(
                new RemediationOutcome(pending.Diagnosis, result.Stopped ?? RemediationStatus.Rejected, pending.Proposal, result.Detail), cancellationToken);
        }
    }
}

/// <summary>
/// The only node that changes the system, and only ever reached through the gate. If running the action fails after a
/// human approved it, the outcome says so (<see cref="RemediationStatus.Failed"/>) instead of crashing the run or passing as a fix.
/// </summary>
[YieldsOutput(typeof(RemediationOutcome))]
public sealed class ExecuteExecutor(RemediationSettings settings) : Executor<ClearedRemediation>(ExecutorId)
{
    public const string ExecutorId = "execute-remediation";

    public override async ValueTask HandleAsync(ClearedRemediation message, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        RemediationOutcome outcome;
        try
        {
            var done = await settings.Executor.ExecuteAsync(message.Proposal.Action, message.Proposal.Target, cancellationToken);
            outcome = new RemediationOutcome(message.Diagnosis, RemediationStatus.Executed, message.Proposal, done);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = new RemediationOutcome(
                message.Diagnosis,
                RemediationStatus.Failed,
                message.Proposal,
                $"{message.Proposal.Action} on {message.Proposal.Target} was approved but failed ({ex.GetType().Name}: {ex.Message}). The state of the service is not known.");
        }

        await context.YieldOutputAsync(outcome, cancellationToken);
    }
}
