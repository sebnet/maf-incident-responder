namespace IncidentResponder.Core;

/// <summary>
/// A past incident that a person confirmed, kept so that the next similar incident can be matched with it ("incident
/// memory", Phase 2). Only confirmed incidents are stored: a wrong diagnosis saved as knowledge would pull later
/// incidents in the wrong direction. No AI dependency here, like the rest of Core.
/// </summary>
/// <param name="Id">Short and unique, e.g. <c>inc-20261125-1432-a1b2</c>. The agent cites it as <c>incident:&lt;id&gt;</c>.</param>
/// <param name="ConfirmedAt">When a person confirmed it. Shown with the record: a fix from last year may no longer apply.</param>
/// <param name="Fix">What actually fixed it, as told by the person who confirmed. Null when not known: then the record is only a diagnosis.</param>
/// <param name="Symptoms">What the diagnosis said it saw, in the model's words (its evidence summaries). Searched, so it matters.</param>
/// <param name="Signals">
/// What the tools actually returned during the diagnosis (tool, arguments and a shortened result), written by code, not by
/// the model. Not searched. It is the factual record behind the model's words, and raw material for a postmortem later.
/// </param>
public sealed record IncidentRecord(
    string Id,
    DateTimeOffset ConfirmedAt,
    string Service,
    RootCauseCategory Category,
    string RootCause,
    string? Fix,
    IReadOnlyList<string> Symptoms,
    IReadOnlyList<string> Signals);
