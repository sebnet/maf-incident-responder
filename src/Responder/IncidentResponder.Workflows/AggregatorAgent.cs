using System.Globalization;
using System.Text;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Workflows;

/// <summary>
/// The model that ranks what the investigators found and writes the final <see cref="Diagnosis"/> (the same type the
/// Phase 1 agent returns, so the same evals apply). No tools: it can only reason over the findings it is given.
/// </summary>
public static class AggregatorAgent
{
    public const string Name = "Aggregator";

    // Prompt is code (AGENTS.md section 6.8): reviewed in diffs, every change followed by an eval run.
    public static readonly string Instructions =
        $"""
        You are the last step of an incident investigation for a small e-commerce system with these services:
        {ServiceMap.Describe()}
        loadgen is synthetic traffic: never a root cause.

        You receive the alert and the findings of the investigators, each with a status:
        - Confirmed: the telemetry supports the hypothesis.
        - RuledOut: it was checked and does not hold.
        - Inconclusive: it was checked but nothing could be concluded (read the summary for why).
        - Skipped: nobody looked. It says nothing about the system: never treat it as "checked and fine".

        Write the diagnosis from the findings only:
        - Do not add facts they do not contain. Every evidence item you cite must come from the findings, with its source.
        - The root cause service is where the problem originates, which may differ from the service that alerted.
          A Confirmed finding about a service that is called outranks the symptoms seen in its caller.
        - Quote the exact error messages the findings report.
        - If nothing is Confirmed, say so: category Unknown, low confidence, and say what is missing.
        - Confidence reflects how well the evidence supports the cause.
        - Suggested actions are concrete and follow from the findings. You cannot change anything yourself.
        """;

    private const string Description = "Ranks the investigators' findings into one diagnosis.";

    /// <summary>
    /// The user message. Findings are listed in a fixed order (by kind), not in arrival order: the barrier delivers them
    /// in no guaranteed order and the same incident should produce the same prompt. Part of the prompt.
    /// </summary>
    public static string Request(Alert alert, IEnumerable<Finding> findings)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(findings);

        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Alert fired at {alert.FiredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC on {alert.Service} (signal: {alert.Signal}):")
            .AppendLine(alert.Description)
            .AppendLine()
            .AppendLine("Findings:");

        foreach (var finding in findings.OrderBy(f => f.Kind))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- {finding.Kind} [{finding.Status}]: {finding.Summary}");
            foreach (var evidence in finding.Evidence)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"    evidence {evidence.Source}: {evidence.Summary}");
            }
        }

        return text.Append("Write the diagnosis.").ToString();
    }

    public static AIAgent Create(IChatClient chatClient, bool sensitiveTelemetry = false)
    {
        ArgumentNullException.ThrowIfNull(chatClient);

        return chatClient
            .AsAIAgent(instructions: Instructions, name: Name, description: Description)
            .AsBuilder()
            .UseOpenTelemetry(OnCallAssistant.TelemetrySourceName, configure: agent => agent.EnableSensitiveData = sensitiveTelemetry)
            .Build();
    }

    /// <summary>Always a fresh session: the diagnosis depends on the alert and the findings only.</summary>
    public static async Task<AgentResponse<Diagnosis>> SummarizeAsync(
        AIAgent agent, Alert alert, IEnumerable<Finding> findings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentSession session = await agent.CreateSessionAsync(cancellationToken);
        return await agent.RunAsync<Diagnosis>(Request(alert, findings), session, cancellationToken: cancellationToken);
    }
}
