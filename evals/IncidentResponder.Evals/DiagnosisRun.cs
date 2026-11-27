using System.Globalization;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Telemetry;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace IncidentResponder.Evals;

/// <summary>What every run shares. The agent itself is NOT shared: each run builds its own (see DiagnosisRun).</summary>
/// <param name="SensitiveTelemetry">Put prompts, tool results and answers on the agent's spans (to inspect failed runs).</param>
/// <param name="McpServerPath">
/// Full path to IncidentResponder.McpServer.dll. When set, each run gets its tools from its own MCP server process
/// (started with that run's not-before) instead of in-process.
/// </param>
/// <param name="Lgtm">LGTM URLs handed to the MCP server. Only used with <paramref name="McpServerPath"/>.</param>
/// <param name="Runbooks">
/// Indexed runbooks, shared by all runs (the index is read-only). When set, every run's agent gets the closest
/// sections added to its input. Null = Phase 1 agent, the baseline to compare against.
/// </param>
/// <param name="Oracle">
/// Experiment, see <see cref="OracleMode"/>: with <paramref name="Runbooks"/> set, the agent is given each scenario's
/// expected sections instead of a search result. Not a valid score for the agent.
/// </param>
/// <param name="WholeRunbooks">
/// With <paramref name="Runbooks"/>: the agent gets every section of each runbook the search touched, not only the
/// sections it matched (<see cref="RunbookSearch.CreateContextProvider"/>). Ignored in oracle mode.
/// </param>
/// <param name="Memory">
/// A FIXED, hand-written set of past incidents (<c>Evals:MemoryPath</c>), shared by all runs and read-only: the runner never
/// calls <see cref="IncidentMemory.AddAsync"/>, so runs cannot learn from each other. Null = no memory, no search tool.
/// </param>
public sealed record EvalContext(
    IChatClient ChatClient,
    ITelemetryQuery Telemetry,
    TimeProvider Time,
    IOptions<BudgetOptions> Budget,
    ILoggerFactory LoggerFactory,
    bool SensitiveTelemetry = false,
    string? McpServerPath = null,
    LgtmOptions? Lgtm = null,
    RunbookSearch? Runbooks = null,
    bool Oracle = false,
    bool WholeRunbooks = false,
    IncidentMemory? Memory = null);

/// <summary>One diagnosis with the real model, for one scenario run.</summary>
public static class DiagnosisRun
{
    /// <summary>
    /// Builds a fresh agent for this run, whose tools never look before <paramref name="notBefore"/>, and diagnoses
    /// the alert. A fresh agent per run means no state is shared between runs (tools, middleware, session).
    /// Returns the whole response: the runner reads Result, Usage and Messages from it.
    /// </summary>
    /// <param name="retrieved">
    /// When given (and RAG is on), receives every runbook section the search returned during this run, in order. The
    /// caller owns the list, so it still has what was retrieved if the run then fails.
    /// </param>
    /// <param name="oracleSections">
    /// Oracle experiment only: the sections to give the agent instead of searching (<see cref="OracleMode"/>). Null is the
    /// normal search.
    /// </param>
    public static async Task<AgentResponse<Diagnosis>> RunAsync(
        EvalContext context,
        Alert alert,
        DateTimeOffset notBefore,
        CancellationToken cancellationToken,
        List<RunbookHit>? retrieved = null,
        IReadOnlyList<string>? oracleSections = null,
        List<string>? incidentIds = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(alert);

        var middleware = new ToolCallMiddleware(context.LoggerFactory.CreateLogger<ToolCallMiddleware>(), context.Budget);
        // The ids of every past incident the search returns, so the run can be scored on what the agent was actually shown.
        var memoryContext = context.Memory?.CreateContextProvider(
            loggerFactory: context.LoggerFactory,
            onSearch: incidentIds is null ? null : hits => incidentIds.AddRange(hits.Select(h => h.Record.Id)));
        Action<IReadOnlyList<RunbookHit>>? record = retrieved is null ? null : hits => retrieved.AddRange(hits);
        var runbookContext = context.Runbooks is null
            ? null
            : oracleSections is null
                ? context.Runbooks.CreateContextProvider(loggerFactory: context.LoggerFactory, onSearch: record, wholeRunbooks: context.WholeRunbooks)
                : context.Runbooks.CreateOracleContextProvider(oracleSections, context.LoggerFactory, record);

        if (string.IsNullOrWhiteSpace(context.McpServerPath))
        {
            var agent = OnCallAssistant.Create(
                context.ChatClient,
                new TelemetryTools(context.Telemetry, context.Time, notBefore),
                middleware,
                context.SensitiveTelemetry,
                runbookContext,
                memoryContext);

            // DiagnoseAsync starts its own fresh session.
            return await OnCallAssistant.DiagnoseAsync(agent, alert, cancellationToken).ConfigureAwait(false);
        }

        // Same tools, other place: one MCP server per run (about a second to start), so the not-before is per run too.
        // `dotnet <dll>` and not `dotnet run`: build output on stdout would corrupt the protocol.
        var lgtm = context.Lgtm ?? LgtmOptions.LocalDefaults;
        await using var mcpClient = await McpClient.CreateAsync(
            new StdioClientTransport(new()
            {
                Name = "IncidentResponderTools",
                Command = "dotnet",
                Arguments =
                [
                    context.McpServerPath,
                    "--NotBefore", notBefore.ToString("O", CultureInfo.InvariantCulture),
                    "--Lgtm:Loki", lgtm.Loki.ToString(),
                    "--Lgtm:Prometheus", lgtm.Prometheus.ToString(),
                    "--Lgtm:Tempo", lgtm.Tempo.ToString(),
                ],
            }),
            cancellationToken: cancellationToken).ConfigureAwait(false);
        IList<AITool> tools = [.. (await mcpClient.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).Cast<AITool>()];

        var mcpAgent = OnCallAssistant.Create(context.ChatClient, tools, middleware, context.SensitiveTelemetry, runbookContext, memoryContext);
        // The response is complete when this returns (messages and usage are plain data): the server can stop after it.
        return await OnCallAssistant.DiagnoseAsync(mcpAgent, alert, cancellationToken).ConfigureAwait(false);
    }
}
