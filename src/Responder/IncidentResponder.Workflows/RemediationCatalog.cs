using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

/// <summary>
/// What is known for certain about each allowed action, written in code and not by the model: which signals say whether it
/// is still safe to run, and what it risks. After a human changes the action, the record must describe what actually
/// runs, so the risk text comes from here and not from the model's suggestion for the original action.
/// </summary>
public static class RemediationCatalog
{
    /// <summary>
    /// "Is the service failing more than 5% of its requests?", the same threshold as the alert, as "true" or "false".
    /// A symptom visible in telemetry, so the probe can read it without touching the lab's control endpoint (AGENTS.md
    /// section 6.5). Recorded when the proposal is made; if it is no longer true when the human answers, the problem went
    /// away or changed and the proposal is no longer what the human reviewed.
    /// </summary>
    public const string ErrorRateAbove5Percent = "error-rate-above-5pct";

    /// <summary>
    /// The signals recorded when a proposal is made and rechecked before it runs.
    /// TODO(F3): add a latency signal when a second action or a latency scenario needs one.
    /// </summary>
    public static IReadOnlyList<string> SignalsFor(RemediationAction action) => action switch
    {
        RemediationAction.RestartService => [ErrorRateAbove5Percent],
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not an allowed action."),
    };

    public static string RiskOf(RemediationAction action) => action switch
    {
        RemediationAction.RestartService => "The service is unavailable while it restarts, and requests in flight fail.",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not an allowed action."),
    };
}
