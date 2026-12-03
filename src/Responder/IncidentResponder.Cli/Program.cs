using System.Text.Json;
using IncidentResponder.Agents;
using IncidentResponder.Cli;
using IncidentResponder.Core;
using IncidentResponder.Telemetry;
using IncidentResponder.Workflows;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// Phase 1 entry point: an interactive on-call assistant in the terminal.
// Config: appsettings.json + user-secrets (Development). See README "Run".
var builder = Host.CreateApplicationBuilder(args);

var endpoint = builder.Configuration["Foundry:ProjectEndpoint"];
if (string.IsNullOrWhiteSpace(endpoint))
{
    Console.Error.WriteLine("Foundry:ProjectEndpoint is not set. Run: dotnet user-secrets set \"Foundry:ProjectEndpoint\" \"https://<resource>.services.ai.azure.com/api/projects/<project>\"");
    return 1;
}

var model = builder.Configuration["Foundry:Model"] ?? "gpt-5.4-mini";
var lgtm = new LgtmOptions(
    new Uri(builder.Configuration["Lgtm:Loki"] ?? LgtmOptions.LocalDefaults.Loki.ToString()),
    new Uri(builder.Configuration["Lgtm:Prometheus"] ?? LgtmOptions.LocalDefaults.Prometheus.ToString()),
    new Uri(builder.Configuration["Lgtm:Tempo"] ?? LgtmOptions.LocalDefaults.Tempo.ToString()));

// The agent's own traces and metrics → LGTM (Tempo / Prometheus), next to the lab's. Logs stay on the console:
// exported, they would land in Loki next to the logs the agent's tools query.
var telemetry = builder.Configuration.GetSection("Telemetry");
var otlp = new Uri(telemetry["OtlpEndpoint"] ?? "http://localhost:4319");
var sensitiveTelemetry = telemetry.GetValue<bool>("SensitiveData");
builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(telemetry["ServiceName"] ?? "incident-responder"))
    .WithTracing(tracing => tracing
        .AddSource(OnCallAssistant.TelemetrySourceName)
        .AddHttpClientInstrumentation() // tool queries to Loki/Prometheus/Tempo and calls to Foundry, as child spans
        .AddOtlpExporter(o => { o.Protocol = OtlpExportProtocol.HttpProtobuf; o.Endpoint = new Uri(otlp, "v1/traces"); }))
    .WithMetrics(metrics => metrics
        .AddMeter(OnCallAssistant.TelemetrySourceName) // token usage and operation duration
        .AddOtlpExporter(o => { o.Protocol = OtlpExportProtocol.HttpProtobuf; o.Endpoint = new Uri(otlp, "v1/metrics"); }));
// Not UseOtlpExporter(): it also turns on log export. A programmatic Endpoint is used as-is, hence the /v1/... paths.

// Tools: in-process by default. With Mcp:ServerPath set, the CLI starts that MCP server as a child process (stdio)
// and the agent gets its tools from it. Same tools, same descriptions: only where they run changes.
// The server is started with `dotnet <path to IncidentResponder.McpServer.dll>` (not `dotnet run`: build output
// on stdout would corrupt the protocol) and receives the LGTM URLs as command-line arguments.
McpClient? mcpClient = null;
IList<AITool>? mcpTools = null;
var mcpServerPath = builder.Configuration["Mcp:ServerPath"];
if (!string.IsNullOrWhiteSpace(mcpServerPath))
{
    // A relative path is resolved from the current directory, which differs between `dotnet run` and the IDE.
    mcpServerPath = Path.GetFullPath(mcpServerPath);
    if (!File.Exists(mcpServerPath))
    {
        Console.Error.WriteLine($"Mcp:ServerPath does not exist: {mcpServerPath}. Build IncidentResponder.McpServer and use the full path to its .dll (or leave the setting empty to use the tools in-process).");
        return 1;
    }

    mcpClient = await McpClient.CreateAsync(new StdioClientTransport(new()
    {
        Name = "IncidentResponderTools",
        Command = "dotnet",
        Arguments =
        [
            mcpServerPath,
            "--Lgtm:Loki", lgtm.Loki.ToString(),
            "--Lgtm:Prometheus", lgtm.Prometheus.ToString(),
            "--Lgtm:Tempo", lgtm.Tempo.ToString(),
        ],
    }));
    mcpTools = [.. (await mcpClient.ListToolsAsync()).Cast<AITool>()];
}

await using var mcpLease = mcpClient; // disposes the client (and stops the server process) on exit; null is fine

// Runbooks (Phase 2 RAG): off unless Runbooks:Path is set. The runbooks are embedded once, now, with the embedding
// model of Foundry:EmbeddingModel (same resource as the chat model); every run then gets the closest sections added
// to its input. Checked here so a wrong setting fails before the first question, not silently as "no RAG".
//
// Incident memory (Phase 2): off unless Memory:Path is set (a JSON file; created on the first /confirm). Same embedding
// model as the runbooks. The agent gets a search tool for it; nothing is saved unless a person types /confirm.
RunbookSearch? runbooks = null;
IncidentMemory? memory = null;
IEmbeddingGenerator<string, Embedding<float>>? embeddings = null; // also embeds every query later: lives as long as the CLI
var runbooksPath = builder.Configuration["Runbooks:Path"];
var memoryPath = builder.Configuration["Memory:Path"];
if (!string.IsNullOrWhiteSpace(runbooksPath) || !string.IsNullOrWhiteSpace(memoryPath))
{
    var embeddingModel = builder.Configuration["Foundry:EmbeddingModel"];
    if (string.IsNullOrWhiteSpace(embeddingModel))
    {
        Console.Error.WriteLine("Runbooks:Path or Memory:Path is set but Foundry:EmbeddingModel is not (the deployment name, e.g. text-embedding-3-small).");
        return 1;
    }

    embeddings = ChatClientFactory.CreateFoundryEmbeddings(new Uri(endpoint), embeddingModel);
}

if (!string.IsNullOrWhiteSpace(runbooksPath))
{
    runbooksPath = Path.GetFullPath(runbooksPath);
    if (!Directory.Exists(runbooksPath))
    {
        Console.Error.WriteLine($"Runbooks:Path does not exist: {runbooksPath}.");
        return 1;
    }

    runbooks = await RunbookSearch.LoadAsync(embeddings!, runbooksPath);
}

if (!string.IsNullOrWhiteSpace(memoryPath))
{
    // Unlike the runbooks folder, the file may not exist yet: the first /confirm creates it.
    memoryPath = Path.GetFullPath(memoryPath);
    try
    {
        memory = await IncidentMemory.LoadAsync(embeddings!, memoryPath);
    }
    catch (InvalidDataException ex)
    {
        // A path that is not a file, or a file that is not valid: say so now, not at the first /confirm.
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

// Remediation (Phase 3, used by /workflow): off unless Remediation:AppHostPath is set. When on, /workflow ends by proposing
// a restart of the service the diagnosis blames, and runs it ONLY if the person at the terminal approves. The restart
// goes through the Aspire CLI against the lab's AppHost, so this only ever touches the lab. Checked here so a wrong
// setting fails before the first question, not at the moment of an approval.
var remediationAppHost = builder.Configuration["Remediation:AppHostPath"];
var remediationMinutes = builder.Configuration.GetValue("Remediation:TimeToLiveMinutes", (int)RemediationValidator.DefaultTimeToLive.TotalMinutes);
if (!string.IsNullOrWhiteSpace(remediationAppHost))
{
    remediationAppHost = Path.GetFullPath(remediationAppHost);
    if (!File.Exists(remediationAppHost) && !Directory.Exists(remediationAppHost))
    {
        Console.Error.WriteLine($"Remediation:AppHostPath does not exist: {remediationAppHost}. Use the lab's AppHost project (src/Lab/IncidentLab.AppHost/IncidentLab.AppHost.csproj) or leave the setting empty to turn remediation off.");
        return 1;
    }

    if (remediationMinutes < 1)
    {
        Console.Error.WriteLine($"Remediation:TimeToLiveMinutes must be at least 1 (it is {remediationMinutes}).");
        return 1;
    }
}

using var embeddingsLease = embeddings; // null is fine; taken after the blocks so it holds the real generator
using var runbooksLease = runbooks;
using var memoryLease = memory;

builder.Services.Configure<BudgetOptions>(builder.Configuration.GetSection("Budget"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(lgtm);
builder.Services.AddHttpClient<ITelemetryQuery, LgtmTelemetryQuery>();
builder.Services.AddSingleton<TelemetryTools>();
builder.Services.AddSingleton<ToolCallMiddleware>();
builder.Services.AddSingleton<IChatClient>(_ => ChatClientFactory.CreateFoundry(new Uri(endpoint), model));
builder.Services.AddSingleton(sp => OnCallAssistant.Create(
    sp.GetRequiredService<IChatClient>(),
    mcpTools ?? sp.GetRequiredService<TelemetryTools>().AsAITools(),
    sp.GetRequiredService<ToolCallMiddleware>(),
    sensitiveTelemetry,
    runbooks?.CreateContextProvider(loggerFactory: sp.GetRequiredService<ILoggerFactory>()),
    memory?.CreateContextProvider(loggerFactory: sp.GetRequiredService<ILoggerFactory>())));

using var host = builder.Build();
await host.StartAsync(); // starts the OpenTelemetry providers (hosted service); StopAsync at the end flushes them

var agent = host.Services.GetRequiredService<AIAgent>();
// Phase 3, used by /workflow: triage, one investigator per kind (each with its own tools) and the aggregator. Like the
// on-call agent above they use the MCP tools when Mcp:ServerPath is set. They get no runbooks or memory (TODO(F3)).
var workflowAgents = InvestigationAgents.Create(
    host.Services.GetRequiredService<IChatClient>(),
    mcpTools ?? host.Services.GetRequiredService<TelemetryTools>().AsAITools(),
    host.Services.GetRequiredService<ToolCallMiddleware>(),
    sensitiveTelemetry);
AgentSession session = await agent.CreateSessionAsync();

var time = host.Services.GetRequiredService<TimeProvider>();

RemediationSettings? remediation = string.IsNullOrWhiteSpace(remediationAppHost)
    ? null
    : new RemediationSettings(
        new TelemetryRemediationProbe(host.Services.GetRequiredService<ITelemetryQuery>(), time),
        new AspireRemediationExecutor(new AspireRemediationOptions(remediationAppHost, [.. ServiceMap.Services]), new ProcessCommandRunner(), time),
        time,
        TimeSpan.FromMinutes(remediationMinutes));
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

Console.WriteLine($"{OnCallAssistant.Name} ({model}). Ask e.g. \"what's wrong with orders-api?\". Empty line to exit.");
Console.WriteLine(mcpTools is null
    ? "Tools: in-process."
    : $"Tools: {mcpTools.Count} from the MCP server ({string.Join(", ", mcpTools.Select(t => t.Name))}).");
Console.WriteLine(runbooks is null
    ? "Runbooks: off."
    : $"Runbooks: {runbooks.SectionCount} sections from {runbooksPath}.");
Console.WriteLine(memory is null
    ? "Memory: off."
    : $"Memory: {memory.Records.Count} confirmed incidents in {memoryPath}.");
Console.WriteLine(remediation is null
    ? "Remediation: off."
    : $"Remediation: /workflow proposes a restart and runs it only if you approve (lab AppHost {remediationAppHost}, valid {remediationMinutes} min).");
Console.WriteLine("Commands: /new (new chat session), /diagnose <service> (structured diagnosis, always a fresh session),\n          /workflow <service> (the same investigation as a workflow, streaming each step).");
if (memory is not null)
{
    Console.WriteLine("          /confirm [what fixed it] (save the last diagnosis to memory), /reject (discard it), /memory (list).");
}

// The last /diagnose, waiting for a person to confirm or reject it. Only a confirmed diagnosis is ever saved.
AgentResponse<Diagnosis>? lastDiagnosis = null;
while (true)
{
    Console.Write("\n> ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input))
    {
        break;
    }

    if (input.Trim() == "/new")
    {
        session = await agent.CreateSessionAsync();
        Console.WriteLine("(new session)");
        continue;
    }

    if (input.StartsWith("/diagnose", StringComparison.OrdinalIgnoreCase))
    {
        var service = input["/diagnose".Length..].Trim();
        if (service.Length == 0)
        {
            Console.WriteLine("Usage: /diagnose <service>, e.g. /diagnose orders-api");
            continue;
        }

        // A manual alert: the eval runner will pass the scenario's real one instead.
        var alert = new Alert(service, "manual", $"Manual diagnosis requested for {service}.", time.GetUtcNow());
        var response = await OnCallAssistant.DiagnoseAsync(agent, alert);
        Console.WriteLine(JsonSerializer.Serialize(response.Result, json));
        Console.WriteLine($"(tokens: {response.Usage?.InputTokenCount} in, {response.Usage?.OutputTokenCount} out)");
        lastDiagnosis = response;
        if (memory is not null)
        {
            Console.WriteLine("(Was it right? /confirm [what fixed it] saves it to memory, /reject discards it.)");
        }

        continue;
    }

    if (input.StartsWith("/workflow", StringComparison.OrdinalIgnoreCase))
    {
        var service = input["/workflow".Length..].Trim();
        if (service.Length == 0)
        {
            Console.WriteLine("Usage: /workflow <service>, e.g. /workflow orders-api");
            continue;
        }

        // Phase 3: the same investigation as /diagnose, but as a workflow. Events stream as each node starts and finishes.
        var alert = new Alert(service, "manual", $"Manual diagnosis requested for {service}.", time.GetUtcNow());
        var started = new Dictionary<string, long>();
        long investigatorIn = 0, investigatorOut = 0;
        void PrintEvent(WorkflowEvent evt)
        {
            switch (evt)
            {
                case ExecutorInvokedEvent invoked:
                    started[invoked.ExecutorId] = Environment.TickCount64;
                    Console.WriteLine($"  -> {invoked.ExecutorId} started");
                    break;
                case ExecutorCompletedEvent done:
                    Console.WriteLine($"  <- {done.ExecutorId} done ({Environment.TickCount64 - started.GetValueOrDefault(done.ExecutorId):N0} ms)");
                    if (done.Data is Triage triaged)
                    {
                        foreach (var hypothesis in triaged.Hypotheses)
                        {
                            Console.WriteLine($"       [{hypothesis.Kind}] {hypothesis.Service}: {hypothesis.Statement}");
                        }
                    }
                    else if (done.Data is Finding finding)
                    {
                        // Investigators run in parallel: their lines interleave and arrive in no fixed order.
                        Console.WriteLine($"       {finding.Kind}: {finding.Status} - {finding.Summary}");
                        investigatorIn += finding.InputTokens;
                        investigatorOut += finding.OutputTokens;
                    }

                    break;
            }
        }

        if (remediation is null)
        {
            var diagnosis = await InvestigationWorkflow.RunAsync(workflowAgents, alert, PrintEvent);
            Console.WriteLine(JsonSerializer.Serialize(diagnosis, json));
            Console.WriteLine($"(investigator tokens: {investigatorIn} in, {investigatorOut} out; triage and aggregate not counted yet)");
            Console.WriteLine("(Remediation is off: set Remediation:AppHostPath to let /workflow propose a restart.)");
            continue;
        }

        // The workflow stops at the approval port until this answers. Nothing that changes the lab runs before then, and the
        // gate rechecks the expiry and the preconditions after it.
        var result = await InvestigationWorkflow.RunWithRemediationAsync(
            workflowAgents,
            alert,
            remediation,
            (proposal, ct) => ConsoleApproval.AskAsync(proposal, time, Console.In, Console.Out, ct),
            PrintEvent);
        Console.WriteLine(JsonSerializer.Serialize(result.Diagnosis, json));
        Console.WriteLine($"Remediation: {result.Remediation.Status}. {result.Remediation.Detail}");
        Console.WriteLine($"(investigator tokens: {investigatorIn} in, {investigatorOut} out; triage, aggregate and remediation not counted yet)");
        continue;
    }

    if (input.StartsWith("/confirm", StringComparison.OrdinalIgnoreCase))
    {
        if (memory is null)
        {
            Console.WriteLine("Memory is off: set Memory:Path (and Foundry:EmbeddingModel) to save confirmed incidents.");
        }
        else if (lastDiagnosis is null)
        {
            Console.WriteLine("Nothing to confirm: run /diagnose <service> first.");
        }
        else
        {
            var record = IncidentRecords.From(lastDiagnosis.Result, lastDiagnosis.Messages, input["/confirm".Length..], time);
            await memory.AddAsync(record);
            lastDiagnosis = null;
            Console.WriteLine($"Saved {record.Id} ({memory.Records.Count} in memory)." +
                (record.Fix is null ? " No fix recorded: say what fixed it next time with /confirm <what fixed it>." : string.Empty));
        }

        continue;
    }

    if (input.Trim().Equals("/reject", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine(lastDiagnosis is null ? "Nothing to reject." : "Discarded: not saved.");
        lastDiagnosis = null;
        continue;
    }

    if (input.Trim().Equals("/memory", StringComparison.OrdinalIgnoreCase))
    {
        if (memory is null || memory.Records.Count == 0)
        {
            Console.WriteLine(memory is null ? "Memory is off." : "Memory is empty.");
        }

        foreach (var incident in memory?.Records ?? [])
        {
            Console.WriteLine($"{incident.Id}  {incident.ConfirmedAt:yyyy-MM-dd}  {incident.Service}  {incident.Category}  fix: {incident.Fix ?? "not recorded"}");
        }

        continue;
    }

    await foreach (var update in agent.RunStreamingAsync(input, session))
    {
        Console.Write(update);
    }

    Console.WriteLine();
}

await host.StopAsync();
return 0;
