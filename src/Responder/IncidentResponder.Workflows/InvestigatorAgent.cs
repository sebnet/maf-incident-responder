using System.Globalization;
using System.Text;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Workflows;

/// <summary>
/// One investigator model per kind: the Phase 1 telemetry tools, but only the ones that kind needs, and a prompt that
/// checks one thing. Structured output (<see cref="InvestigatorReport"/>), always a fresh session.
/// </summary>
public static class InvestigatorAgent
{
    // Prompts are code (AGENTS.md section 6.8). The shared part and each kind's part are separate so a change to one
    // kind can be told apart in an eval.
    private static readonly string Shared =
        $"""
        You are one investigator in an incident investigation for a small e-commerce system with these services:
        {ServiceMap.Describe()}
        loadgen is synthetic traffic: ignore it.

        You are given the alert and the hypotheses of your kind to check. Check only those: other investigators check the rest.
        You can only read telemetry, with the tools you have. You cannot change anything.
        Never guess. A claim needs a tool result behind it: if the telemetry does not show it, say it is inconclusive and what is missing.
        Answer with a verdict, a short summary and the evidence you actually read.
        """;

    private static string KindInstructions(InvestigatorKind kind) => kind switch
    {
        InvestigatorKind.Application =>
            """

            Your kind is Application: errors or exceptions in the hypothesis's own service, in its code or its data.
            Read that service's error logs, and a sample trace of the top error group when it helps to see where it fails.
            Quote the exact error message and its count in the summary.
            """,
        InvestigatorKind.Dependencies =>
            """

            Your kind is Dependencies: the hypothesis is about a service that another service calls.
            Read the error logs of THAT service (the callee), not only the caller's: the caller usually only reports
            "HTTP 500 from the callee", and the real message is in the callee's own logs.
            Use the error_rate metric to see when it started, and a sample trace to confirm where the call fails.
            Quote the exact error message and its count in the summary.
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No investigator exists for this kind yet (see Investigators.Available)."),
    };

    public static string InstructionsFor(InvestigatorKind kind) => Shared + KindInstructions(kind);

    /// <summary>
    /// The tools of each kind: narrow on purpose. An Application investigator reads one service's logs and traces and has
    /// no use for metrics; a Dependencies investigator also needs the metric to say when it started.
    /// </summary>
    public static IReadOnlyList<string> ToolNamesFor(InvestigatorKind kind) => kind switch
    {
        InvestigatorKind.Application => [TelemetryTools.GetErrorLogsName, TelemetryTools.GetTraceName],
        InvestigatorKind.Dependencies => [TelemetryTools.GetErrorLogsName, TelemetryTools.GetMetricName, TelemetryTools.GetTraceName],
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "No investigator exists for this kind yet (see Investigators.Available)."),
    };

    public static string NameFor(InvestigatorKind kind) => $"Investigator-{kind}";

    /// <summary>The user message: the alert, and only the hypotheses of this investigator's kind. Part of the prompt.</summary>
    public static string Request(Alert alert, IReadOnlyList<Hypothesis> hypotheses)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(hypotheses);

        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Alert fired at {alert.FiredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC on {alert.Service} (signal: {alert.Signal}):")
            .AppendLine(alert.Description)
            .AppendLine("Hypotheses to check:");
        for (var i = 0; i < hypotheses.Count; i++)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {hypotheses[i].Service}: {hypotheses[i].Statement}");
        }

        return text.Append("Check them with the tools and report.").ToString();
    }

    /// <param name="tools">All the tools there are (in-process or from the MCP server): the kind's subset is picked by name.</param>
    public static AIAgent Create(
        IChatClient chatClient,
        IList<AITool> tools,
        ToolCallMiddleware toolMiddleware,
        InvestigatorKind kind,
        bool sensitiveTelemetry = false)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(toolMiddleware);

        var names = ToolNamesFor(kind);
        var picked = names.Select(name => tools.FirstOrDefault(t => t.Name == name)
            ?? throw new InvalidOperationException($"The {kind} investigator needs the tool '{name}', which was not provided.")).ToList();

        return chatClient
            .AsAIAgent(instructions: InstructionsFor(kind), name: NameFor(kind), description: $"Checks {kind} hypotheses with read-only telemetry tools.", tools: picked)
            .AsBuilder()
            .UseOpenTelemetry(OnCallAssistant.TelemetrySourceName, configure: agent => agent.EnableSensitiveData = sensitiveTelemetry)
            .Use(toolMiddleware.InvokeAsync)
            .Build();
    }

    /// <summary>Always a fresh session: an investigation depends on the alert and its hypotheses only.</summary>
    public static async Task<AgentResponse<InvestigatorReport>> InvestigateAsync(
        AIAgent agent, Alert alert, IReadOnlyList<Hypothesis> hypotheses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentSession session = await agent.CreateSessionAsync(cancellationToken);
        return await agent.RunAsync<InvestigatorReport>(Request(alert, hypotheses), session, cancellationToken: cancellationToken);
    }
}
