namespace IncidentResponder.Core;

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
