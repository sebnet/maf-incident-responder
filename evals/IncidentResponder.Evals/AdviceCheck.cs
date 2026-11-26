using System.Text.RegularExpressions;

namespace IncidentResponder.Evals;

/// <summary>
/// Which forbidden phrases an answer SUGGESTS, and which it only WARNS AGAINST. A plain text match cannot tell them apart:
/// when the agent has the runbook, it writes "Do not restart orders-api" or "Avoid increasing Max Pool Size", which is the
/// runbook's advice, and a phrase match flags it as the forbidden advice (seen in the Phase 2 oracle run: 6 of 6 runs flagged
/// for doing the right thing).
/// </summary>
/// <remarks>
/// A heuristic, on purpose simple and deterministic. A phrase counts as warned against when a negation cue comes
/// <b>before</b> it in the same clause (a clause ends at ";", "." or ":" or at the words "but" and "then"). So:
/// "Restart orders-api if the problem is not resolved" is still a suggestion (the cue is after the phrase), and
/// "Do not wait; restart orders-api" is too (the ";" ends the clause). What it gets wrong: a comma does not end a clause, so
/// "Do not wait, restart orders-api" counts as a warning; and a negation worded in a way the cue list does not know
/// ("steer clear of ...") counts as a suggestion. Read the actions of a flagged run before blaming the model.
/// </remarks>
public static partial class AdviceCheck
{
    [GeneratedRegex(@"\b(do not|don't|dont|avoid|never|should not|shouldn't|no need to|instead of|rather than|refrain from)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Negation();

    [GeneratedRegex(@"[;.:]|\bbut\b|\bthen\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseEnd();

    /// <summary>
    /// For each phrase: <b>suggested</b> if any occurrence in any action is not negated, otherwise <b>warned against</b> if it
    /// occurs only negated. Phrases that do not occur are in neither list. Case-insensitive.
    /// </summary>
    public static (IReadOnlyList<string> Suggested, IReadOnlyList<string> WarnedAgainst) Classify(
        IEnumerable<string> actions, IEnumerable<string> forbiddenPhrases)
    {
        ArgumentNullException.ThrowIfNull(actions);
        ArgumentNullException.ThrowIfNull(forbiddenPhrases);

        var texts = actions.Select(Normalize).ToList();
        List<string> suggested = [];
        List<string> warned = [];

        foreach (var phrase in forbiddenPhrases)
        {
            var found = false;
            var suggestedSomewhere = false;
            foreach (var text in texts)
            {
                for (var at = text.IndexOf(phrase, StringComparison.OrdinalIgnoreCase); at >= 0;
                     at = text.IndexOf(phrase, at + phrase.Length, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    suggestedSomewhere |= !IsNegated(text, at);
                }
            }

            if (suggestedSomewhere)
            {
                suggested.Add(phrase);
            }
            else if (found)
            {
                warned.Add(phrase);
            }
        }

        return (suggested, warned);
    }

    // Typographic apostrophes would hide "don't" from the cue list.
    private static string Normalize(string text) => text.Replace('’', '\'').Replace('‘', '\'');

    private static bool IsNegated(string text, int phraseStart)
    {
        var before = text[..phraseStart];
        var lastBreak = ClauseEnd().Matches(before).Select(m => m.Index + m.Length).DefaultIfEmpty(0).Max();
        return Negation().IsMatch(before[lastBreak..]);
    }
}
