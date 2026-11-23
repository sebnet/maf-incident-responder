using IncidentResponder.Agents;
using IncidentResponder.Telemetry;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;


var builder = Host.CreateEmptyApplicationBuilder(null);
builder.Configuration.AddEnvironmentVariables().AddCommandLine(args);

// stdout is the MCP protocol channel: nothing else may write to it. Logs go to stderr.
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

// Same defaults as the CLI. Env vars use "__" for ":", e.g. Lgtm__Loki=http://localhost:3100
var lgtm = new LgtmOptions(
    new Uri(builder.Configuration["Lgtm:Loki"] ?? LgtmOptions.LocalDefaults.Loki.ToString()),
    new Uri(builder.Configuration["Lgtm:Prometheus"] ?? LgtmOptions.LocalDefaults.Prometheus.ToString()),
    new Uri(builder.Configuration["Lgtm:Tempo"] ?? LgtmOptions.LocalDefaults.Tempo.ToString()));
// One long-lived process, three tools: no DI needed to build them.
using var http = new HttpClient();
var tools = new TelemetryTools(new LgtmTelemetryQuery(http, lgtm), TimeProvider.System);

builder.Services
    .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "IncidentResponderMCP", Version = "1.0.0" })
    .WithStdioServerTransport()
    .WithTools(tools.AsAITools().OfType<AIFunction>().Select(f => McpServerTool.Create(f)));

await builder.Build().RunAsync();
