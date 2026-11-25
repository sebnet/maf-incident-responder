using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Aspire service defaults for the lab services: OpenTelemetry, health checks, service discovery, resilience.
/// Based on the standard Aspire template.
/// </summary>
public static class Extensions
{
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";
    private const string OpsEndpointPath = "/_ops"; // lab control endpoints (IncidentLab.Platform)

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        // Framework request/HTTP-client chatter only at Warning and above. Without this, every request writes about
        // 5 Information lines (about 1,400 lines/min for orders-api), which buries the signal the responder needs, and the
        // request logs would also show calls to the control endpoints. Unhandled exceptions are logged at Error by
        // Microsoft.AspNetCore.Diagnostics, so they still get through. App logs (e.g. "Order created") are unaffected.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
        builder.Logging.AddFilter("Polly", LogLevel.Warning);
        builder.Logging.AddFilter("Npgsql", LogLevel.Warning); // logs every command at Information; DB spans carry that detail

        builder.ConfigureOpenTelemetry();
        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // NOTE: the standard resilience handler retries transient failures. That partially masks injected
            // faults, exactly like in production. Keep it: it makes the incidents more realistic.
            http.AddStandardResilienceHandler(options =>
            {
                // The wait between attempts is not an HTTP call, so no span covers it. Record it as an event on the
                // caller's current span (e.g. POST /orders) so a slow request with fast child spans explains itself.
                options.Retry.OnRetry = args =>
                {
                    Activity.Current?.AddEvent(new ActivityEvent("http.client.retry", tags: new ActivityTagsCollection
                    {
                        ["retry.attempt"] = args.AttemptNumber + 1,
                        ["retry.delay_ms"] = (long)args.RetryDelay.TotalMilliseconds,
                        ["retry.outcome"] = args.Outcome.Exception?.GetType().Name
                            ?? ((int?)args.Outcome.Result?.StatusCode)?.ToString(CultureInfo.InvariantCulture),
                    }));
                    return default;
                };
            });
            http.AddServiceDiscovery();
        });

        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                // Polly's resilience.polly.strategy.events: retries, circuit openings, timeouts, by strategy.
                .AddMeter("Polly"))
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddAspNetCoreInstrumentation(options =>
                    // Health checks and the lab control endpoints (fault injection) never show up in traces.
                    // The responder must diagnose from symptoms, not by reading the control API calls.
                    options.Filter = context => !IsInfrastructurePath(context.Request.Path))
                .AddHttpClientInstrumentation());

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Lab only: always exposed. In a real app, restrict these.
        app.MapHealthChecks(HealthEndpointPath);
        app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains("live"),
        });

        return app;
    }

    private static bool IsInfrastructurePath(PathString path) =>
        path.StartsWithSegments(HealthEndpointPath)
        || path.StartsWithSegments(AlivenessEndpointPath)
        || path.StartsWithSegments(OpsEndpointPath);
}
