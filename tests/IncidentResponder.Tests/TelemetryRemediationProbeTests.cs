using IncidentResponder.Core;
using IncidentResponder.Telemetry;
using IncidentResponder.Tests.Fakes;

namespace IncidentResponder.Tests;

/// <summary>
/// The probe turns a metric into the stable "true" / "false" the gate compares as text. The cases that matter are the
/// ones where it must NOT answer: no data and unknown signals are "cannot tell", never "fine".
/// </summary>
public sealed class TelemetryRemediationProbeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (TelemetryRemediationProbe Probe, StubTelemetryQuery Telemetry) Create(double? last)
    {
        var telemetry = new StubTelemetryQuery
        {
            MetricResponder = query => last is { } value
                ? new MetricSummary(query.Service, query.Metric, query.Window, value, value, value, value, [new MetricPoint(Now, value)])
                : new MetricSummary(query.Service, query.Metric, query.Window, 0, 0, 0, 0, []),
        };
        return (new TelemetryRemediationProbe(telemetry, new FixedTimeProvider(Now)), telemetry);
    }

    [Theory]
    [InlineData(0.6, "true")]
    [InlineData(0.0501, "true")]
    [InlineData(0.05, "false")] // "above 5%" is strictly above
    [InlineData(0.01, "false")]
    [InlineData(0.0, "false")]
    public async Task Reads_whether_the_last_error_ratio_is_above_five_percent(double last, string expected)
    {
        var (probe, _) = Create(last);

        Assert.Equal(expected, await probe.ReadAsync(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", Ct));
    }

    [Fact]
    public async Task Asks_for_the_error_rate_of_the_target_over_the_last_five_minutes()
    {
        var (probe, telemetry) = Create(0.2);

        await probe.ReadAsync(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", Ct);

        var query = Assert.Single(telemetry.MetricQueries);
        Assert.Equal(("catalog-api", Metrics.ErrorRate), (query.Service, query.Metric));
        Assert.Equal(new TimeWindow(Now - TimeSpan.FromMinutes(5), Now), query.Window);
    }

    [Fact]
    public async Task No_data_in_the_window_is_cannot_tell_not_false()
    {
        // A service that is down receives no traffic either: zeros from the metric must not read as "healthy".
        var (probe, _) = Create(last: null);

        Assert.Null(await probe.ReadAsync(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", Ct));
    }

    [Fact]
    public async Task A_signal_it_does_not_know_is_cannot_tell_and_nothing_is_queried()
    {
        var (probe, telemetry) = Create(0.9);

        Assert.Null(await probe.ReadAsync("fault-active", "catalog-api", Ct));
        Assert.Empty(telemetry.MetricQueries);
    }

    [Fact]
    public async Task A_failing_telemetry_backend_is_not_swallowed_the_caller_decides()
    {
        var telemetry = new FailingTelemetry();
        var probe = new TelemetryRemediationProbe(telemetry, new FixedTimeProvider(Now));

        await Assert.ThrowsAsync<HttpRequestException>(() => probe.ReadAsync(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", Ct));
    }

    private sealed class FailingTelemetry : ITelemetryQuery
    {
        public Task<LogSummary> QueryLogsAsync(LogQuery query, CancellationToken cancellationToken = default) => throw new HttpRequestException("down");

        public Task<MetricSummary> QueryMetricAsync(MetricQuery query, CancellationToken cancellationToken = default) => throw new HttpRequestException("down");

        public Task<TraceSummary?> GetTraceAsync(string traceId, CancellationToken cancellationToken = default) => throw new HttpRequestException("down");
    }
}
