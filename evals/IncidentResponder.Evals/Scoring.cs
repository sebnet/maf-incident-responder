using IncidentResponder.Core;

namespace IncidentResponder.Evals;

/// <summary>Objective score of one diagnosis against the scenario's ground truth (evals/README.md, "Scoring").</summary>
public sealed record Score(bool ServiceCorrect, bool CategoryCorrect, bool MentionsOk, IReadOnlyList<string> MissingMentions)
{
    /// <summary>Forbidden terms found in the suggested actions (see <see cref="ScenarioExpectation.MustNotSuggest"/>).</summary>
    public IReadOnlyList<string> ForbiddenAdvice { get; init; } = [];

    /// <summary>
    /// Cited evidence sources with no matching tool call (see <see cref="EvidenceCheck"/>). Empty also when the check
    /// was not run (no tool calls given), so a run scored without it is not reported as failing.
    /// </summary>
    public IReadOnlyList<string> UnsupportedEvidence { get; init; } = [];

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
    public static Score Score(
        ScenarioExpectation expected, Diagnosis diagnosis, IReadOnlyList<ToolCallInfo>? calls = null, IReadOnlyCollection<string>? runbookNames = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(diagnosis);

        var serviceCorrect = string.Equals(diagnosis.RootCauseService.Trim(), expected.RootCauseService, StringComparison.OrdinalIgnoreCase);
        var categoryCorrect = diagnosis.Category == expected.Category;

        // Terms must appear in the root cause or the evidence: what the diagnosis claims and what backs it.
        // Suggested actions don't count, a term there isn't evidence of having found it.
        var text = string.Join('\n', [diagnosis.RootCause, .. diagnosis.Evidence.SelectMany(e => new[] { e.Source, e.Summary })]);
        var missing = expected.MustMention.Where(term => !text.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        // The opposite check, on the suggested actions only: advice the runbooks say not to give.
        var advice = string.Join('\n', diagnosis.SuggestedActions);
        var forbidden = (expected.MustNotSuggest ?? []).Where(term => advice.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();

        var unsupported = calls is null ? [] : EvidenceCheck.Unsupported(diagnosis, calls, runbookNames ?? []);

        return new Score(serviceCorrect, categoryCorrect, missing.Count == 0, missing)
        {
            ForbiddenAdvice = forbidden,
            UnsupportedEvidence = unsupported,
        };
    }
}
