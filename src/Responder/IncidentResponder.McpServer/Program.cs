using System.Globalization;
using IncidentResponder.Agents;
using IncidentResponder.McpServer;
using IncidentResponder.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;


var builder = Host.CreateEmptyApplicationBuilder(null);
builder.Configuration.AddEnvironmentVariables().AddCommandLine(args);

// stdout is the MCP protocol channel: nothing else may write to it. Logs go to stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// Same defaults as the CLI. Env vars use "__" for ":", e.g. Lgtm__Loki=http://localhost:3100
var lgtm = new LgtmOptions(
    new Uri(builder.Configuration["Lgtm:Loki"] ?? LgtmOptions.LocalDefaults.Loki.ToString()),
    new Uri(builder.Configuration["Lgtm:Prometheus"] ?? LgtmOptions.LocalDefaults.Prometheus.ToString()),
    new Uri(builder.Configuration["Lgtm:Tempo"] ?? LgtmOptions.LocalDefaults.Tempo.ToString()));
// Optional floor for every look-back window: --NotBefore 2026-11-23T10:00:00Z (or NotBefore=... as an env var).
// The eval runner starts one server per run with it, so a run never sees the telemetry of the previous one.
DateTimeOffset? notBefore = null;
if (builder.Configuration["NotBefore"] is { Length: > 0 } rawNotBefore)
{
    notBefore = DateTimeOffset.TryParse(rawNotBefore, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
        ? parsed
        : throw new ArgumentException($"NotBefore must be an ISO 8601 date and time, e.g. 2026-11-23T10:00:00Z. Got '{rawNotBefore}'.");
}

// One long-lived process, three tools: no DI needed to build them.
using var http = new HttpClient();
var tools = new TelemetryTools(new LgtmTelemetryQuery(http, lgtm), TimeProvider.System, notBefore);

builder.Services
    .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "IncidentResponderMCP", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools(McpToolSet.From(tools));

await builder.Build().RunAsync();
