using IncidentResponder.Core;

namespace IncidentResponder.Tests.Fakes;

/// <summary>
/// Stands in for the thing that changes the system, and records every call. The tests that matter most assert that
/// <see cref="Calls"/> is empty: after a rejection, an expiry or a drift, nothing may run.
/// </summary>
public sealed class RecordingRemediationExecutor : IRemediationExecutor
{
    public List<(RemediationAction Action, string Target)> Calls { get; } = [];

    /// <summary>When set, running the action throws it.</summary>
    public Exception? Failure { get; init; }

    public Task<string> ExecuteAsync(RemediationAction action, string target, CancellationToken cancellationToken = default)
    {
        Calls.Add((action, target));
        return Failure is null ? Task.FromResult($"{action} ran on {target}.") : throw Failure;
    }
}
