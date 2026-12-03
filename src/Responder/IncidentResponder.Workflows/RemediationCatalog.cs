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
    /// The signals recorded when a proposal is made and rechecked before it runs.
    /// TODO(F3): decide with the remediation tools which signals exist in the lab and which of them each action needs.
    /// </summary>
    public static IReadOnlyList<string> SignalsFor(RemediationAction action) => action switch
    {
        RemediationAction.ClearFault => ["fault-active"],
        RemediationAction.RestartService => ["fault-active"],
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not an allowed action."),
    };

    public static string RiskOf(RemediationAction action) => action switch
    {
        RemediationAction.ClearFault => "Requests in flight when the fault is removed may fail once.",
        RemediationAction.RestartService => "The service is unavailable while it restarts, and requests in flight fail.",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Not an allowed action."),
    };
}
