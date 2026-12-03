using IncidentResponder.Core;

namespace IncidentResponder.Telemetry;

/// <summary>
/// Reads the signals of the remediation step from telemetry, the same way the investigators do. It never reads the lab's
/// own state (the control endpoint is the answer key, AGENTS.md section 6.5): a precondition is a symptom a person on call
/// could see in Grafana. Read-only.
/// </summary>
public sealed class TelemetryRemediationProbe(ITelemetryQuery telemetry, TimeProvider time) : IRemediationProbe
{
    /// <summary>
    /// How far back the error ratio is read. The metric needs at least two minutes of samples to compute a rate, and
    /// the last point of the series is the one used: how bad it is now, not an average of the whole window.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    public async Task<string?> ReadAsync(string signal, string target, CancellationToken cancellationToken = default)
    {
        // A signal this probe does not know cannot be confirmed. Null, never "false": "not failing" must not be a guess.
        if (!string.Equals(signal, RemediationSignals.ErrorRateAbove5Percent, StringComparison.Ordinal))
        {
            return null;
        }

        var summary = await telemetry.QueryMetricAsync(
            new MetricQuery(target, Metrics.ErrorRate, new TimeWindow(time.GetUtcNow() - Window, time.GetUtcNow())), cancellationToken);

        // No point at all means no requests in the window (or no data). That is not "the service is fine": a service that
        // is down also receives no traffic. Say it cannot be told, and the caller treats that as not confirmed.
        if (summary.Series.Count == 0)
        {
            return null;
        }

        return summary.Last > RemediationSignals.ErrorRateThreshold ? "true" : "false";
    }
}
