using System.Diagnostics.CodeAnalysis;
using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

/// <summary>
/// Plain code that turns what the remediation model suggested into a <see cref="RemediationProposal"/>, or refuses.
/// The model judges which action fits; code enforces what is known for certain (AGENTS.md section 6.1): the action is in
/// the allowed set, the target is a real service and is the one with the root cause, and there is something to recheck
/// before anything runs. The expiry is set here, from an injected clock, so it can be asserted exactly.
/// </summary>
public static class RemediationValidator
{
    /// <summary>
    /// How long a proposal stays valid. A default for callers that do not configure it: the right value depends on how
    /// fast a team answers. Counted from the moment the proposal is built, not from when a human sees it.
    /// </summary>
    public static readonly TimeSpan DefaultTimeToLive = TimeSpan.FromMinutes(10);

    /// <param name="diagnosis">What the investigation concluded.</param>
    /// <param name="suggestion">What the model suggested; null counts as "no action".</param>
    /// <param name="observed">
    /// What the probe read from the system when the proposal is made: the values the gate will compare against later.
    /// Read by code, never taken from the model.
    /// </param>
    /// <param name="reason">Why there is no proposal. Meant for the incident record, so a person can read it.</param>
    public static bool TryBuild(
        Diagnosis diagnosis,
        RemediationSuggestion? suggestion,
        IReadOnlyList<Precondition>? observed,
        TimeProvider time,
        TimeSpan timeToLive,
        [NotNullWhen(true)] out RemediationProposal? proposal,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeToLive, TimeSpan.Zero);

        proposal = null;

        // Nothing to act on: acting on a guess changes a running system for no reason.
        if (diagnosis.Category == RootCauseCategory.Unknown)
        {
            reason = "The diagnosis is Unknown: there is nothing to act on.";
            return false;
        }

        if (suggestion?.Action is not { } action)
        {
            reason = "No allowed action fits the diagnosis.";
            return false;
        }

        // A value outside the enum can arrive from a model that ignores its schema or from a human edit.
        if (!Enum.IsDefined(action))
        {
            reason = $"'{action}' is not an allowed action.";
            return false;
        }

        if (!ServiceMap.TryNormalize(suggestion.Target, out var target))
        {
            reason = $"'{suggestion.Target}' is not a service of the system.";
            return false;
        }

        // Fix the cause, not the symptom: the first fan-out run suggested resetting a circuit breaker in the service that
        // only showed the symptom. The action must run against the service the diagnosis blames.
        if (!ServiceMap.TryNormalize(diagnosis.RootCauseService, out var rootCause) || !string.Equals(target, rootCause, StringComparison.Ordinal))
        {
            reason = $"The action targets {target}, but the diagnosis puts the root cause in {diagnosis.RootCauseService}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(suggestion.Risk) || string.IsNullOrWhiteSpace(suggestion.Rationale))
        {
            reason = "A proposal needs both its risk and its rationale: the human decides from them.";
            return false;
        }

        // Without a precondition the gate would have nothing to recheck, and an approval would be blanket permission.
        if (observed is not { Count: > 0 })
        {
            reason = "No precondition could be read from the system, so there is nothing to recheck before running it.";
            return false;
        }

        proposal = new RemediationProposal(
            action,
            target,
            suggestion.Risk.Trim(),
            suggestion.Rationale.Trim(),
            [.. observed],
            time.GetUtcNow() + timeToLive);
        reason = string.Empty;
        return true;
    }
}
