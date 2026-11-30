using IncidentResponder.Agents;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Workflows;

/// <summary>
/// Every model the workflow uses, one agent per node that needs one. Separate agents on purpose: each has its own
/// prompt and tools, and later its own model (a cheap one for triage, for instance).
/// </summary>
/// <param name="Triage">No tools.</param>
/// <param name="InvestigatorsByKind">One per <see cref="Investigators.Available"/> kind, each with only its own tools.</param>
/// <param name="Aggregator">No tools.</param>
public sealed record InvestigationAgents(AIAgent Triage, IReadOnlyDictionary<InvestigatorKind, AIAgent> InvestigatorsByKind, AIAgent Aggregator)
{
    /// <summary>All agents on one chat client. TODO(F3): a client per node once the evals show where a cheaper model is enough.</summary>
    public static InvestigationAgents Create(IChatClient chatClient, IList<AITool> tools, ToolCallMiddleware toolMiddleware, bool sensitiveTelemetry = false) =>
        new(
            TriageAgent.Create(chatClient, sensitiveTelemetry),
            Investigators.Available.ToDictionary(kind => kind, kind => InvestigatorAgent.Create(chatClient, tools, toolMiddleware, kind, sensitiveTelemetry)),
            AggregatorAgent.Create(chatClient, sensitiveTelemetry));
}
