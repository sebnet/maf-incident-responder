using IncidentResponder.Core;

namespace IncidentResponder.Tests.Fakes;

/// <summary>
/// A scripted view of the system for the remediation step. Values can change between reads (that is how a test makes the
/// world drift after a proposal), and every read is recorded.
/// </summary>
public sealed class StubRemediationProbe : IRemediationProbe
{
    private readonly Dictionary<(string Signal, string Target), string?> _values = [];
    private readonly HashSet<(string Signal, string Target)> _failing = [];

    public List<(string Signal, string Target)> Reads { get; } = [];

    public StubRemediationProbe With(string signal, string target, string? value)
    {
        _values[(signal, target)] = value;
        return this;
    }

    /// <summary>Reading this signal throws, like a telemetry backend that is down.</summary>
    public StubRemediationProbe Failing(string signal, string target)
    {
        _failing.Add((signal, target));
        return this;
    }

    public Task<string?> ReadAsync(string signal, string target, CancellationToken cancellationToken = default)
    {
        Reads.Add((signal, target));
        return _failing.Contains((signal, target))
            ? throw new HttpRequestException("connection refused")
            : Task.FromResult(_values.GetValueOrDefault((signal, target)));
    }
}
