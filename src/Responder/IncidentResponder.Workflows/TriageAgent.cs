using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Workflows;

/// <summary>
/// The triage model: a ChatClientAgent with no tools. It reads the alert and the service map in its prompt and proposes
/// hypotheses with structured output (RunAsync&lt;T&gt;, the same mechanism as the Diagnosis).
/// </summary>
public static class TriageAgent
{
    public const string Name = "Triage";

    // Prompt is code (AGENTS.md section 6.8): reviewed in diffs, and every change is followed by an eval run.
    // The service list comes from ServiceMap, so the prompt and the validator can't disagree about what exists.
    public static readonly string Instructions =
        $"""
        You are the triage step of an incident investigation for a small e-commerce system with these services:
        {ServiceMap.Describe()}
        loadgen is synthetic traffic: never a hypothesis.

        You cannot read any telemetry. From the alert alone, list what is worth investigating.
        Each hypothesis has a kind (what check would confirm it), a service and one sentence.
        Rules:
        - At most {TriageValidator.MaxHypotheses} hypotheses, the most plausible first. Few good ones beat many vague ones.
        - A hypothesis is a suspicion to check, not a conclusion: do not state a root cause as fact.
        - The cause is often NOT in the service that alerts: consider the services it calls.
        - Use only the service names above.
        - Only these kinds can be checked right now: {string.Join(", ", Investigators.Available)}. Do not propose other kinds.
        """;

    private const string Description = "Turns an alert into a short list of hypotheses to investigate.";

    /// <summary>The user message for a triage. Part of the prompt.</summary>
    public static string Request(Alert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        return $"""
            Alert fired at {alert.FiredAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC on {alert.Service} (signal: {alert.Signal}):
            {alert.Description}
            List the hypotheses worth investigating.
            """;
    }

    public static AIAgent Create(IChatClient chatClient, bool sensitiveTelemetry = false)
    {
        ArgumentNullException.ThrowIfNull(chatClient);

        return chatClient
            .AsAIAgent(instructions: Instructions, name: Name, description: Description)
            .AsBuilder()
            // Same ActivitySource as the on-call agent: its spans show up next to it in Tempo.
            .UseOpenTelemetry(OnCallAssistant.TelemetrySourceName, configure: agent => agent.EnableSensitiveData = sensitiveTelemetry)
            .Build();
    }

    /// <summary>Always a fresh session: a triage must depend on the alert only.</summary>
    public static async Task<AgentResponse<TriageProposal>> ProposeAsync(AIAgent agent, Alert alert, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);

        AgentSession session = await agent.CreateSessionAsync(cancellationToken);
        return await agent.RunAsync<TriageProposal>(Request(alert), session, cancellationToken: cancellationToken);
    }
}
