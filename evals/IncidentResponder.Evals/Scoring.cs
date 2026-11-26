using IncidentResponder.Core;

namespace IncidentResponder.Evals;

/// <summary>Objective score of one diagnosis against the scenario's ground truth (evals/README.md, "Scoring").</summary>
public sealed record Score(bool ServiceCorrect, bool CategoryCorrect, bool MentionsOk, IReadOnlyList<string> MissingMentions)
{
    /// <summary>
    /// Forbidden terms the agent SUGGESTS (see <see cref="ScenarioExpectation.MustNotSuggest"/> and <see cref="AdviceCheck"/>).
    /// A term it only warns against is not here.
    /// </summary>
    public IReadOnlyList<string> ForbiddenAdvice { get; init; } = [];

    /// <summary>
    /// Forbidden terms the agent mentions only to warn against them ("Do not restart orders-api"): what the runbook says,
    /// so a sign that it was taken on board. Not a failure.
    /// </summary>
    public IReadOnlyList<string> WarnedAgainst { get; init; } = [];

    /// <summary>
    /// Cited evidence sources with no matching tool call (see <see cref="EvidenceCheck"/>). Empty also when the check
    /// was not run (no tool calls given), so a run scored without it is not reported as failing.
    /// </summary>
    public IReadOnlyList<string> UnsupportedEvidence { get; init; } = [];

    /// <summary>
    /// Did the search put every <see cref="ScenarioExpectation.RelevantSections"/> in front of the agent? Null when it does
    /// not apply (RAG off, or the scenario names no relevant section). Not part of the answer's score: it judges the search,
    /// and tells whether the advice result can say anything about the runbook at all.
    /// </summary>
    public bool? RetrievalHit { get; init; }

    /// <summary>The expected sections the search did not return (empty when <see cref="RetrievalHit"/> is true or null).</summary>
    public IReadOnlyList<string> MissingSections { get; init; } = [];

    /// <summary>
    /// Is the diagnosis right? Deliberately NOT including <see cref="AdviceOk"/>: this keeps the number comparable
    /// with the Phase 1 results, which were scored before the advice check existed.
    /// </summary>
    public bool AllCorrect => ServiceCorrect && CategoryCorrect && MentionsOk;

    /// <summary>No advice the runbooks forbid. Scored apart from the diagnosis: it is what Phase 2's runbooks should change.</summary>
    public bool AdviceOk => ForbiddenAdvice.Count == 0;

    /// <summary>Every cited source corresponds to something the agent did. Scored apart from the diagnosis, like <see cref="AdviceOk"/>.</summary>
    public bool EvidenceOk => UnsupportedEvidence.Count == 0;
}

public static class Scorer
{
    /// <param name="calls">
    /// The run's tool calls. When given, the cited evidence is checked against them (<see cref="EvidenceCheck"/>);
    /// when null the evidence check is skipped.
    /// </param>
    /// <param name="runbookNames">Names of the runbooks the agent could cite; empty when RAG is off.</param>
    /// <param name="retrieved">
    /// The sections the search returned during the run. Null when RAG was off (retrieval does not apply). An empty list
    /// means RAG was on and returned nothing: a miss, not "not applicable".
    /// </param>
    public static Score Score(
        ScenarioExpectation expected,
        Diagnosis diagnosis,
        IReadOnlyList<ToolCallInfo>? calls = null,
        IReadOnlyCollection<string>? runbookNames = null,
        IReadOnlyList<RetrievedSection>? retrieved = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(diagnosis);

        var serviceCorrect = string.Equals(diagnosis.RootCauseService.Trim(), expected.RootCauseService, StringComparison.OrdinalIgnoreCase);
        var categoryCorrect = diagnosis.Category == expected.Category;

        // Terms must appear in the root cause or the evidence: what the diagnosis claims and what backs it.
        // Suggested actions don't count, a term there isn't evidence of having found it.
        var text = string.Join('\n', [diagnosis.RootCause, .. diagnosis.Evidence.SelectMany(e => new[] { e.Source, e.Summary })]);
        var missing = expected.MustMention.Where(term => !text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        // The opposite check, on the suggested actions only: advice the runbooks say not to give. A phrase that the agent
        // only warns against ("Do not restart orders-api") is not a suggestion of it: see AdviceCheck.
        var (forbidden, warnedAgainst) = AdviceCheck.Classify(diagnosis.SuggestedActions, expected.MustNotSuggest ?? []);

        var unsupported = calls is null ? [] : EvidenceCheck.Unsupported(diagnosis, calls, runbookNames ?? []);

        // The search, judged apart from the answer: were the sections a human marked as relevant in front of the agent?
        var applicable = retrieved is not null && expected.RelevantSections is { Count: > 0 };
        var missingSections = applicable
            ? expected.RelevantSections!.Where(section => !retrieved!.Any(r => string.Equals(r.Key, section.Trim(), StringComparison.OrdinalIgnoreCase))).ToList()
            : [];

        return new Score(serviceCorrect, categoryCorrect, missing.Count == 0, missing)
        {
            ForbiddenAdvice = forbidden,
            WarnedAgainst = warnedAgainst,
            UnsupportedEvidence = unsupported,
            RetrievalHit = applicable ? missingSections.Count == 0 : null,
            MissingSections = missingSections,
        };
    }
}
