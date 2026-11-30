using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

// The messages that travel along the edges. Each executor declares one of these as input and one as output, so the
// compiler checks the wiring (compare with an AIAgent on an edge: ChatMessage in, List<ChatMessage> out).
// Plain records on purpose: Phase 3 checkpoints serialize every message that is in flight.

/// <summary>What the triage step hands to the investigation: the alert and what to look into.</summary>
/// <param name="Alert">The alert that opened the incident, carried along so later steps do not need to look it up.</param>
/// <param name="Hypotheses">
/// Short statements to investigate. TODO(F3): produced by an LLM triage with structured output; for now a fixed one.
/// </param>
public sealed record Triage(Alert Alert, IReadOnlyList<string> Hypotheses);

/// <summary>What the investigation found. Carries the run's token usage so the cost of a step is visible downstream.</summary>
public sealed record Investigation(Alert Alert, Diagnosis Diagnosis, long InputTokens, long OutputTokens);
