using System.Globalization;
using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

/// <summary>
/// What the gate decided. Exactly one of the two is set: <see cref="Cleared"/> is the proposal that may run (possibly with
/// a different action, if a human modified it), <see cref="Stopped"/> is why nothing runs.
/// </summary>
public sealed record GateResult(RemediationProposal? Cleared, RemediationStatus? Stopped, string Detail);

/// <summary>
/// The last check before anything changes: plain code, no model. An approval is for the situation the human saw, not
/// blanket permission, so after the answer arrives the gate checks, in this order:
/// 1. what the human answered (reject stops; modify swaps in another allowed action);
/// 2. whether the proposal is still fresh (free: only a clock);
/// 3. whether every precondition still holds (reads the system).
/// Anything that cannot be confirmed stops the run: unreadable counts as changed, never as fine.
/// </summary>
public static class RemediationGate
{
    public static async Task<GateResult> EvaluateAsync(
        RemediationProposal proposal,
        ApprovalDecision decision,
        IRemediationProbe probe,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(time);

        switch (decision.Choice)
        {
            case ApprovalChoice.Approve:
                break;

            case ApprovalChoice.Reject:
                return Stop(RemediationStatus.Rejected, $"Rejected by the operator.{Comment(decision)}");

            case ApprovalChoice.Modify:
                if (decision.ModifiedAction is not { } chosen || !Enum.IsDefined(chosen))
                {
                    // Nothing valid to run, and guessing what the human meant is not an option.
                    return Stop(RemediationStatus.Rejected, $"Modify without an allowed action: nothing runs.{Comment(decision)}");
                }

                // TODO(F3): this swap is not reachable while RestartService is the only action, so no test covers it. When a
                // second action exists, test it: the new action's own risk, the original target, expiry and preconditions.
                if (chosen != proposal.Action)
                {
                    proposal = proposal with
                    {
                        Action = chosen,
                        Risk = RemediationCatalog.RiskOf(chosen),
                        Rationale = $"{proposal.Rationale} Changed by the operator from {proposal.Action} to {chosen}.",
                    };
                }

                break;

            default:
                return Stop(RemediationStatus.Rejected, $"Unknown answer '{decision.Choice}': nothing runs.");
        }

        var now = time.GetUtcNow();
        if (now > proposal.ExpiresAt)
        {
            return Stop(
                RemediationStatus.Expired,
                string.Create(CultureInfo.InvariantCulture, $"The proposal expired at {proposal.ExpiresAt:HH:mm:ss} UTC and the answer came at {now:HH:mm:ss} UTC: nothing runs."));
        }

        foreach (var precondition in proposal.Preconditions)
        {
            string? current;
            try
            {
                current = await probe.ReadAsync(precondition.Signal, precondition.Target, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Stop(RemediationStatus.Drifted, $"Could not read {precondition.Signal} on {precondition.Target} ({ex.GetType().Name}), so it cannot be confirmed: nothing runs.");
            }

            if (current is null)
            {
                return Stop(RemediationStatus.Drifted, $"Could not read {precondition.Signal} on {precondition.Target}, so it cannot be confirmed: nothing runs.");
            }

            if (!string.Equals(current, precondition.Expected, StringComparison.Ordinal))
            {
                return Stop(
                    RemediationStatus.Drifted,
                    $"{precondition.Signal} on {precondition.Target} was '{precondition.Expected}' when proposed and is '{current}' now: nothing runs.");
            }
        }

        return new GateResult(proposal, null, $"Approved, fresh and every precondition still holds.{Comment(decision)}");
    }

    private static GateResult Stop(RemediationStatus status, string detail) => new(null, status, detail);

    private static string Comment(ApprovalDecision decision) =>
        string.IsNullOrWhiteSpace(decision.Comment) ? string.Empty : $" Operator comment: {decision.Comment.Trim()}";
}
