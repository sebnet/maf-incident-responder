using IncidentResponder.Agents;
using IncidentResponder.Evals;
using IncidentResponder.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

// Eval runner. Needs the lab running (it injects faults through /_ops/runtime) and Foundry access (real model, real cost).
// Settings: appsettings.json, user-secrets (shared with the CLI), environment, and the command line, e.g.
//   dotnet run --project evals/IncidentResponder.Evals -- --Evals:Scenarios s01,s02 --Evals:Repetitions 3
// Content root = the program's folder, where appsettings.json is copied. The default (current directory) would miss
// it when launched from the repo root with `dotnet run --project`.
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
var config = builder.Configuration;

var endpoint = config["Foundry:ProjectEndpoint"];
if (string.IsNullOrWhiteSpace(endpoint))
{
    Console.Error.WriteLine("Foundry:ProjectEndpoint is not set (same setting as the CLI: user-secrets or Foundry__ProjectEndpoint).");
    return 1;
}

var model = config["Foundry:Model"] ?? "gpt-5.4-mini";
var evals = config.GetSection("Evals");
var settle = TimeSpan.FromMinutes(evals.GetValue("SettleMinutes", 5.0));
var baseline = TimeSpan.FromMinutes(evals.GetValue("BaselineMinutes", 5.0));
if (baseline > settle)
{
    // The tools may look back to (injection − baseline): that time must be clean, or the run sees the previous one.
    Console.Error.WriteLine($"Evals:BaselineMinutes ({baseline.TotalMinutes}) must not exceed Evals:SettleMinutes ({settle.TotalMinutes}).");
    return 1;
}

var repoRoot = RepoInfo.FindRoot(AppContext.BaseDirectory);
var only = (evals["Scenarios"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
IReadOnlyList<Scenario> scenarios;
try
{
    scenarios = ScenarioLoader.LoadReady(Path.Combine(repoRoot, "evals", "scenarios"), only);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
var pricesSection = config.GetSection("Prices");
if (pricesSection.GetChildren().FirstOrDefault(c => c.Value is not null) is { } flat)
{
    // A scalar directly under Prices: the deployment-name level is missing.
    Console.Error.WriteLine($"""
        Prices:{flat.Key} is a value, but Prices is keyed by deployment name (Foundry:Model). Expected:
          "Prices": {"{"} "{config["Foundry:Model"] ?? "<deployment>"}": {"{"} "InputPerMillion": ..., "CachedInputPerMillion": ..., "OutputPerMillion": ... {"}"} {"}"}
        """);
    return 1;
}

var prices = pricesSection.Get<Dictionary<string, ModelPrice>>() ?? [];
var settings = new EvalSettings(
    evals["Phase"] ?? "phase-1",
    evals.GetValue("Repetitions", 3),
    settle,
    baseline,
    model,
    RepoInfo.Commit(repoRoot),
    RepoInfo.MafVersion(),
    prices);

var labServices = config.GetSection("Lab:Services").GetChildren().ToDictionary(c => c.Key, c => new Uri(c.Value!));
// Checked before anything runs: finding out after the first 5-minute settle wastes the time and, worse, the initial
// "clear all faults" would have silently cleared nothing.
var unknownTargets = scenarios.Select(s => s.Inject.Target).Distinct().Where(t => !labServices.ContainsKey(t)).ToList();
if (labServices.Count == 0 || unknownTargets.Count > 0)
{
    Console.Error.WriteLine(labServices.Count == 0
        ? "Lab:Services is empty: is appsettings.json being loaded?"
        : $"Scenario targets not in Lab:Services: {string.Join(", ", unknownTargets)}. Configured: {string.Join(", ", labServices.Keys)}.");
    return 1;
}
var lgtm = new LgtmOptions(
    new Uri(config["Lgtm:Loki"] ?? LgtmOptions.LocalDefaults.Loki.ToString()),
    new Uri(config["Lgtm:Prometheus"] ?? LgtmOptions.LocalDefaults.Prometheus.ToString()),
    new Uri(config["Lgtm:Tempo"] ?? LgtmOptions.LocalDefaults.Tempo.ToString()));

// Optional: take the tools from an MCP server (one process per run) instead of in-process. Checked now, not at the
// first run, because a wrong path would only show up after the first 5-minute settle.
var mcpServerPath = evals["McpServerPath"];
if (!string.IsNullOrWhiteSpace(mcpServerPath))
{
    mcpServerPath = Path.GetFullPath(mcpServerPath);
    if (!File.Exists(mcpServerPath))
    {
        Console.Error.WriteLine($"Evals:McpServerPath does not exist: {mcpServerPath}. Build IncidentResponder.McpServer and use the full path to its .dll (or leave it empty for in-process tools).");
        return 1;
    }
}
else
{
    mcpServerPath = null;
}

// Optional: runbook RAG. Indexed once here (embedding calls, a few seconds) and shared by all runs. Checked now for
// the same reason as the MCP path: a wrong setting must not show up after the first 5-minute settle, and "RAG off by
// accident" would silently produce a baseline run labelled as a RAG run.
RunbookSearch? runbooks = null;
var runbooksPath = evals["RunbooksPath"];
if (!string.IsNullOrWhiteSpace(runbooksPath))
{
    runbooksPath = Path.GetFullPath(runbooksPath);
    var embeddingModel = config["Foundry:EmbeddingModel"];
    if (!Directory.Exists(runbooksPath) || string.IsNullOrWhiteSpace(embeddingModel))
    {
        Console.Error.WriteLine(string.IsNullOrWhiteSpace(embeddingModel)
            ? "Evals:RunbooksPath is set but Foundry:EmbeddingModel is not (the deployment name, e.g. text-embedding-3-small)."
            : $"Evals:RunbooksPath does not exist: {runbooksPath}.");
        return 1;
    }
}
else
{
    runbooksPath = null;
}

// Optional: a FIXED set of past incidents as the agent's memory (Phase 2). A hand-written file, loaded read-only: the runner
// never saves to it, so runs cannot learn from each other. Checked now for the same reason as the runbooks: a wrong path
// must not turn into "memory off" (or an empty memory) in a run labelled as a memory run.
var memoryPath = evals["MemoryPath"];
if (!string.IsNullOrWhiteSpace(memoryPath))
{
    memoryPath = Path.GetFullPath(memoryPath);
    if (!File.Exists(memoryPath))
    {
        Console.Error.WriteLine($"Evals:MemoryPath does not exist: {memoryPath}. It is the fixed set of past incidents (evals/memory/past-incidents.json).");
        return 1;
    }

    if (string.IsNullOrWhiteSpace(config["Foundry:EmbeddingModel"]))
    {
        Console.Error.WriteLine("Evals:MemoryPath is set but Foundry:EmbeddingModel is not (the deployment name, e.g. text-embedding-3-small).");
        return 1;
    }
}
else
{
    memoryPath = null;
}

// Oracle experiment (OracleMode): the agent is given the scenarios' expected sections instead of a search, to tell
// whether bad answers come from the search or from the model. Checked now, before the first 5-minute settle.
var oracle = evals.GetValue("Oracle", false);
if (oracle)
{
    var oracleError = OracleMode.Check(settings.Phase, scenarios, runbooksPath is not null);
    if (oracleError is not null)
    {
        Console.Error.WriteLine(oracleError);
        return 1;
    }
}

// The agent's spans (and one neutral parent span per run) → LGTM, so a run can be inspected in Tempo by its trace id.
// No HttpClient instrumentation: it would also trace the runner's calls to /_ops/runtime (the fault injection) into
// the Tempo the agent reads. Disposing the provider at the end flushes what is pending.
var telemetry = config.GetSection("Telemetry");
var otlp = new Uri(telemetry["OtlpEndpoint"] ?? "http://localhost:4319");
using var tracerProvider = Sdk.CreateTracerProviderBuilder()
    .ConfigureResource(resource => resource.AddService(telemetry["ServiceName"] ?? "incident-responder-evals"))
    .AddSource(OnCallAssistant.TelemetrySourceName, EvalRunner.ActivitySourceName)
    .AddOtlpExporter(o => { o.Protocol = OtlpExportProtocol.HttpProtobuf; o.Endpoint = new Uri(otlp, "v1/traces"); })
    .Build();

using var host = builder.Build();
using var http = new HttpClient();

// The generator also embeds each run's query, so it lives until the program ends.
using var embeddings = runbooksPath is null && memoryPath is null ? null : ChatClientFactory.CreateFoundryEmbeddings(new Uri(endpoint), config["Foundry:EmbeddingModel"]!);
runbooks = runbooksPath is null ? null : await RunbookSearch.LoadAsync(embeddings!, runbooksPath);
using var runbooksLease = runbooks;

IncidentMemory? memory = null;
if (memoryPath is not null)
{
    try
    {
        memory = await IncidentMemory.LoadAsync(embeddings!, memoryPath);
    }
    catch (InvalidDataException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }

    // An empty set, or a scenario naming an incident that is not in it, would silently score a memory that cannot help.
    var knownIds = memory.Records.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var unknownIds = scenarios
        .SelectMany(s => (s.Expected.RelevantIncidents ?? []).Concat(s.Expected.MisleadingIncidents ?? []))
        .Where(id => !knownIds.Contains(id))
        .Distinct()
        .ToList();
    if (knownIds.Count == 0 || unknownIds.Count > 0)
    {
        Console.Error.WriteLine(knownIds.Count == 0
            ? $"Evals:MemoryPath has no incidents: {memoryPath}."
            : $"Scenarios name incidents that are not in {memoryPath}: {string.Join(", ", unknownIds)}.");
        return 1;
    }
}

using var memoryLease = memory;

if (oracle)
{
    // A typo in a scenario's relevantSections would silently give the agent nothing: fail before the first run.
    try
    {
        foreach (var scenario in scenarios)
        {
            runbooks!.GetSections(scenario.Expected.RelevantSections!);
        }
    }
    catch (ArgumentException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

var wholeRunbooks = evals.GetValue("WholeRunbooks", false);
if (wholeRunbooks && runbooks is null)
{
    Console.Error.WriteLine("Evals:WholeRunbooks needs Evals:RunbooksPath (there is no search to widen).");
    return 1;
}

var context = new EvalContext(
    ChatClientFactory.CreateFoundry(new Uri(endpoint), model),
    new LgtmTelemetryQuery(http, lgtm),
    TimeProvider.System,
    Options.Create(config.GetSection("Budget").Get<BudgetOptions>() ?? new BudgetOptions()),
    host.Services.GetRequiredService<ILoggerFactory>(),
    telemetry.GetValue<bool>("SensitiveData"),
    mcpServerPath,
    lgtm,
    runbooks,
    oracle,
    wholeRunbooks,
    memory);
var runner = new EvalRunner(context, new LabControl(http, labServices), settings, Console.Out);

var runsDir = Path.Combine(repoRoot, "evals", "runs");
Directory.CreateDirectory(runsDir);
var runsFile = Path.Combine(runsDir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{settings.Phase}.jsonl");

var perRun = scenarios.Average(s => (settle + TimeSpan.FromSeconds(s.WarmupSeconds) + TimeSpan.FromMinutes(0.5)).TotalMinutes);
Console.WriteLine($"""
    Eval {settings.Phase}: {string.Join(", ", scenarios.Select(s => s.Id))} × {settings.Repetitions}
      model {model} (estimated price {(prices.ContainsKey(model) ? "configured" : "NOT configured: cost will be unknown")})
      commit {settings.Commit}, MAF {settings.MafVersion}
      tools: {(mcpServerPath is null ? "in-process" : $"MCP server per run ({mcpServerPath})")}
      runbooks: {(runbooks is null ? "off" : $"{runbooks.SectionCount} sections from {runbooksPath}{(wholeRunbooks ? ", whole runbooks" : string.Empty)}")}
      memory: {(memory is null ? "off" : $"{memory.Records.Count} fixed past incidents from {memoryPath} (read-only)")}
      ~{perRun * scenarios.Count * settings.Repetitions:0} min (settle {settle.TotalMinutes} min + warmup + diagnosis, per run)
      runs → {runsFile}
    Ctrl+C stops after clearing the active fault.
    """);

if (oracle)
{
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine(OracleMode.Banner);
    Console.ResetColor();
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    await runner.RunAsync(scenarios, runsFile, cts.Token);
}
catch (OperationCanceledException)
{
    Console.WriteLine("Cancelled. Faults cleared; finished runs are in the runs file.");
}

Console.WriteLine();
if (oracle)
{
    Console.WriteLine(OracleMode.Banner);
}

Console.WriteLine($"Model {model}, commit {settings.Commit}, MAF {settings.MafVersion}, {DateTime.UtcNow:yyyy-MM-dd}");
Console.WriteLine(Summary.ToMarkdown(runner.Records));
return 0;
