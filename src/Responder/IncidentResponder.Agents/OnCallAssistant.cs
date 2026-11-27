using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Agents;

/// <summary>
/// Phase 1: a single ChatClientAgent with read-only telemetry tools.
/// In Phase 3 this same agent becomes an executor inside the investigation workflow.
/// </summary>
public static class OnCallAssistant
{
    public const string Name = "OnCallAssistant";

    // Prompt is versioned in git on purpose: every change is visible in eval results.
    public const string Instructions =
        """
        You are an on-call SRE assistant for a small e-commerce system with these services:
        - orders-api: receives orders, calls catalog-api for prices.
        - catalog-api: product catalog.
        - loadgen: synthetic traffic, ignore it as a root cause.

        How to investigate:
        1. Start from symptoms: error logs and metrics of the service the user mentions.
        2. Follow dependencies: if errors mention a downstream call, investigate that service too.
           The root cause is often NOT in the service that alerts.
        3. Use a sample trace id to confirm where in the call chain the failure happens.
        4. Never guess. If evidence is insufficient, say what is missing.

        When you answer, give: the root cause service, the category, the root cause in one sentence,
        your confidence (0-1), the evidence (source + one-line summary each) and suggested actions.
        You can only read telemetry. You cannot change anything in the system.
        """;

    /// <summary>
    /// Appended to <see cref="Instructions"/> only when the agent has a runbook context provider, so the agent without
    /// RAG keeps the exact Phase 1 prompt and an eval difference can be attributed to the runbooks alone.
    /// "SourceDocName" is the label <see cref="RunbookSearch.CreateContextProvider"/> puts on each retrieved section.
    /// </summary>
    public const string RunbookInstructions =
        """

        Runbooks: the team's runbooks may appear as additional context before you start.
        They are guidance, not evidence: confirm every claim with the tools.
        If a runbook shapes your diagnosis or your suggested actions, cite it as an evidence item
        with source "runbook:<SourceDocName>". If none applies, ignore them.
        """;

    /// <summary>
    /// Appended to the instructions only when the agent has incident memory (<see cref="IncidentMemory"/>), so every other
    /// agent keeps its exact prompt. The search is a tool the model calls, so the paragraph says when and with what: after
    /// reading the logs, with the symptoms. The alert text says nothing about the cause (the s01 and s03 alerts are identical).
    /// </summary>
    public const string MemoryInstructions =
        """

        Past incidents: the team keeps its confirmed earlier incidents, and the search_past_incidents tool searches them.
        Extra step of the investigation: once you have the main symptoms from the logs and metrics, and before you answer,
        call search_past_incidents once with those symptoms (error messages, which metric moved), not with the alert text.
        A result is a hint from an earlier incident, not evidence about this one: check with the tools that the symptoms match
        before you suggest the same fix, and say when they do not. If one helps, cite it as an evidence item with source
        "incident:<id>". If none fits, ignore them.
        """;

    /// <summary>
    /// The user message for a diagnosis. Part of the prompt: changes here are prompt changes (AGENTS.md §6.8).
    /// </summary>
    public static string DiagnoseRequest(Alert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        return $"""
            Alert fired at {alert.FiredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC on {alert.Service} (signal: {alert.Signal}):
            {alert.Description}
            Investigate it with the tools and return your diagnosis.
            """;
    }

    /// <summary>
    /// Investigates an alert with structured output. The response is the full record of the run:
    /// <c>Result</c> is the typed <see cref="Diagnosis"/>, <c>Usage</c> the tokens of all round trips together, and
    /// <c>Messages</c> every tool call, tool result and the final answer (what the eval runner counts).
    /// <c>Result</c> deserializes when read, so an answer that doesn't fit <see cref="Diagnosis"/> throws there.
    /// Used by the CLI's /diagnose command and by the eval runner.
    /// Always starts a fresh session: a diagnosis must not depend on earlier chat, so runs are comparable.
    /// </summary>
    public static async Task<AgentResponse<Diagnosis>> DiagnoseAsync(AIAgent agent, Alert alert, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(alert);

        AgentSession agentSession = await agent.CreateSessionAsync(cancellationToken);
        return await agent.RunAsync<Diagnosis>(DiagnoseRequest(alert), agentSession, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// ActivitySource and Meter name of the agent's OpenTelemetry spans and metrics. The host (CLI, eval runner)
    /// subscribes to it and chooses the exporter; this project only emits.
    /// </summary>
    public const string TelemetrySourceName = "IncidentResponder.Agents";

    private const string Description = "Investigates production symptoms using read-only logs, metrics and traces.";

    /// <param name="sensitiveTelemetry">
    /// Also put prompts, tool arguments, tool results and answers on the spans. Only for the local lab.
    /// </param>
    /// <param name="contextProvider">
    /// Optional extra context added to the model's input before each run (Phase 2: runbooks, see
    /// <see cref="RunbookSearch.CreateContextProvider"/>). Null keeps the Phase 1 agent exactly as it was.
    /// </param>
    /// <param name="memoryProvider">
    /// Optional search over confirmed past incidents (Phase 2, see <see cref="IncidentMemory.CreateContextProvider"/>): a
    /// tool the model calls itself. Null means no memory, and no memory paragraph in the prompt.
    /// </param>
    public static AIAgent Create(
        IChatClient chatClient,
        TelemetryTools tools,
        ToolCallMiddleware toolMiddleware,
        bool sensitiveTelemetry = false,
        AIContextProvider? contextProvider = null,
        AIContextProvider? memoryProvider = null)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return Create(chatClient, tools.AsAITools(), toolMiddleware, sensitiveTelemetry, contextProvider, memoryProvider);
    }

    /// <summary>
    /// Same agent with any list of tools. The agent does not care where a tool runs: in-process functions
    /// (<see cref="TelemetryTools.AsAITools"/>) or tools listed by an MCP client (Phase 2).
    /// </summary>
    public static AIAgent Create(
        IChatClient chatClient,
        IList<AITool> tools,
        ToolCallMiddleware toolMiddleware,
        bool sensitiveTelemetry = false,
        AIContextProvider? contextProvider = null,
        AIContextProvider? memoryProvider = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(toolMiddleware);

        // The shortcut overload has no place for a context provider, so with one the agent is built from options.
        // Without any the Phase 1 construction is kept as it was: "RAG off, no memory" must be the same agent as before.
        // Each provider brings its own paragraph, so an agent only reads about what it has.
        ChatClientAgent agent;
        if (contextProvider is null && memoryProvider is null)
        {
            agent = chatClient.AsAIAgent(instructions: Instructions, name: Name, description: Description, tools: tools);
        }
        else
        {
            AIContextProvider[] providers = [.. new[] { contextProvider, memoryProvider }.OfType<AIContextProvider>()];
            agent = chatClient.AsAIAgent(new ChatClientAgentOptions
            {
                Name = Name,
                Description = Description,
                ChatOptions = new()
                {
                    Instructions = Instructions + (contextProvider is null ? string.Empty : RunbookInstructions) + (memoryProvider is null ? string.Empty : MemoryInstructions),
                    Tools = tools,
                },
                AIContextProviders = providers,
            });
        }

        return agent
            .AsBuilder()
            // Agent-level telemetry: an invoke_agent span per run, and MAF also turns on its chat telemetry below the
            // function-calling loop, so each model round trip gets its own chat span and each tool an execute_tool span.
            // Outermost (first Use), so it sees every run, including runs other middleware might stop.
            .UseOpenTelemetry(TelemetrySourceName, configure: agent => agent.EnableSensitiveData = sensitiveTelemetry)
            .Use(toolMiddleware.InvokeAsync)
            .Build();
    }
}
