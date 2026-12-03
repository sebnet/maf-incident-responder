namespace IncidentResponder.Core;

/// <summary>
/// The signals a <see cref="Precondition"/> can name. Here, not next to the policy that picks them, because the probe that
/// reads them and the catalog that lists them must agree on the spelling without depending on each other.
/// </summary>
public static class RemediationSignals
{
    /// <summary>
    /// "Is the service failing more than 5% of its requests?", the same threshold as the alert, as "true" or "false".
    /// A symptom visible in telemetry, so the probe reads it without touching the lab's control endpoint (AGENTS.md
    /// section 6.5). Recorded when the proposal is made; if it no longer holds when the human answers, the problem went
    /// away or changed and the proposal is not what the human reviewed.
    /// </summary>
    public const string ErrorRateAbove5Percent = "error-rate-above-5pct";

    /// <summary>The ratio of server errors (0..1) above which <see cref="ErrorRateAbove5Percent"/> is "true".</summary>
    public const double ErrorRateThreshold = 0.05;
}

/// <summary>
/// Reads the current state of the system for the remediation step. Read-only. Used twice with the same signals: when a
/// proposal is made (to record what was true) and again right before anything runs (to see whether it still is).
/// Nothing here may change the system, and the implementation must never expose what the lab injects (AGENTS.md section 6.5).
/// </summary>
public interface IRemediationProbe
{
    /// <summary>The current value of a signal on a service, as text, or null when it cannot be read.</summary>
    Task<string?> ReadAsync(string signal, string target, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs a remediation action. The only thing in the system that changes it. It must only be called after the gate has
/// cleared the proposal (a human approval, not expired, preconditions still true). Lab only.
/// </summary>
public interface IRemediationExecutor
{
    /// <returns>One sentence on what was done, for the incident record.</returns>
    Task<string> ExecuteAsync(RemediationAction action, string target, CancellationToken cancellationToken = default);
}
