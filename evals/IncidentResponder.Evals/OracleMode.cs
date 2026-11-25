namespace IncidentResponder.Evals;

/// <summary>
/// The rules around the "oracle" experiment (<c>--Evals:Oracle true</c>): instead of searching, the agent is given the
/// runbook sections the scenario names as relevant, so retrieval is perfect by construction. It measures whether a bad
/// answer comes from the search or from the model. It uses the scenario's answer key, so its numbers are never a valid
/// score for the agent and must never be mixed with the normal RAG-on / RAG-off comparison.
/// </summary>
public static class OracleMode
{
    public const string Banner =
        "ORACLE RETRIEVAL: the agent is given each scenario's expected runbook sections (the answer key) instead of a search. " +
        "A measurement of the model with perfect retrieval, NOT a valid result for the agent: do not compare it with RAG on / off.";

    /// <summary>The phase name must say it, so the results file and any table built from it cannot be taken for a normal run.</summary>
    public const string PhaseMarker = "oracle";

    /// <summary>
    /// Why oracle mode cannot start, or null when it can. Checked before the first run: finding out after the first
    /// 5-minute settle wastes the time.
    /// </summary>
    public static string? Check(string phase, IReadOnlyList<Scenario> scenarios, bool runbooksConfigured)
    {
        ArgumentNullException.ThrowIfNull(phase);
        ArgumentNullException.ThrowIfNull(scenarios);

        if (!phase.Contains(PhaseMarker, StringComparison.OrdinalIgnoreCase))
        {
            return $"Evals:Oracle needs a phase name that contains '{PhaseMarker}' (got '{phase}'), e.g. --Evals:Phase phase-2-oracle, " +
                   "so its results cannot be mistaken for a normal run.";
        }

        if (!runbooksConfigured)
        {
            return "Evals:Oracle needs Evals:RunbooksPath: the runbooks are where the sections it gives the agent come from.";
        }

        var without = scenarios.Where(s => s.Expected.RelevantSections is not { Count: > 0 }).Select(s => s.Id).ToList();
        return without.Count == 0
            ? null
            : $"Evals:Oracle needs expected.relevantSections in every scenario it runs. Missing in: {string.Join(", ", without)}.";
    }
}
