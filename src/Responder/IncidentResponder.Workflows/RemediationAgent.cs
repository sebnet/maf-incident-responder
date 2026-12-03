using System.Globalization;
using System.Text;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Workflows;

/// <summary>
/// The model that suggests which allowed action, if any, fits a diagnosis. No tools: it cannot change anything, and it
/// does not choose preconditions or expiry (code does, see <see cref="RemediationValidator"/>). A human still decides.
/// </summary>
public static class RemediationAgent
{
    public const string Name = "Remediation";

    // Prompt is code (AGENTS.md section 6.8): reviewed in diffs, every change followed by an eval run.
    public static readonly string Instructions =
        $"""
        You are the remediation step of an incident investigation for a small e-commerce system with these services:
        {ServiceMap.Describe()}

        You receive the final diagnosis. Suggest at most ONE action from this list, or none:
        - RestartService: restart the service. It returns the service to a clean state, so it helps when the service is
          stuck or degraded, and does not help when the cause persists after a restart (bad data, a bug in the code).
        This is the only action that exists. The suggested actions inside the diagnosis are advice from an earlier step:
        do not copy them, and never suggest anything that is not in the list above.

        Rules:
        - Act only on the service where the root cause is. Never on a service that merely shows the symptoms.
        - Answer with a null action when the diagnosis is Unknown or its confidence is low, or when the action does not
          address the cause (for example bad data that must be repaired). Doing nothing is a normal, good answer:
          a wrong action on a running service does harm.
        - Risk: what could go wrong if the action runs, in one sentence.
        - Rationale: why this action fixes the diagnosed cause, in one or two sentences, citing the evidence.
        A person reviews your suggestion before anything runs. You cannot change anything yourself.
        """;

    private const string Description = "Suggests one allowed remediation action for a diagnosis, or none.";

    /// <summary>The user message. Part of the prompt.</summary>
    public static string Request(Diagnosis diagnosis)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);

        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Diagnosis (confidence {diagnosis.Confidence:0.00}):")
            .AppendLine(CultureInfo.InvariantCulture, $"- Root cause service: {diagnosis.RootCauseService}")
            .AppendLine(CultureInfo.InvariantCulture, $"- Category: {diagnosis.Category}")
            .AppendLine(CultureInfo.InvariantCulture, $"- Root cause: {diagnosis.RootCause}");

        foreach (var evidence in diagnosis.Evidence ?? [])
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- Evidence {evidence.Source}: {evidence.Summary}");
        }

        foreach (var action in diagnosis.SuggestedActions ?? [])
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"- Earlier advice: {action}");
        }

        return text.Append("Suggest the action, or none.").ToString();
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

    /// <summary>Always a fresh session: the suggestion depends on the diagnosis only.</summary>
    public static async Task<AgentResponse<RemediationSuggestion>> SuggestAsync(
        AIAgent agent, Diagnosis diagnosis, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentSession session = await agent.CreateSessionAsync(cancellationToken);
        return await agent.RunAsync<RemediationSuggestion>(Request(diagnosis), session, cancellationToken: cancellationToken);
    }
}
