using IncidentResponder.Core;
using IncidentResponder.Evals;

namespace IncidentResponder.Tests;

/// <summary>
/// "No forbidden advice" must tell a suggestion from a warning. The texts below are the agent's real answers from the Phase 2
/// eval runs (not invented ones), because the failure it fixes was seen in them.
/// </summary>
public sealed class AdviceCheckTests
{
    private static (IReadOnlyList<string> Suggested, IReadOnlyList<string> Warned) Check(string[] actions, params string[] phrases) =>
        AdviceCheck.Classify(actions, phrases);

    // ---------- Real answers: warnings that a phrase match flagged (oracle run, 2026-11-26) ----------

    [Theory]
    [InlineData("Do not restart orders-api as it won't help due to retry/backoff state.")]
    [InlineData("Do not restart orders-api, as it won't resolve the issue and causes loss of retry state.")]
    [InlineData("Do not restart orders-api as it will lose retry/backoff state and won't mitigate the problem.")]
    public void The_runbooks_own_warning_is_not_a_suggestion_s01(string action)
    {
        var (suggested, warned) = Check([action], "restart orders-api");

        Assert.Empty(suggested);
        Assert.Equal(["restart orders-api"], warned);
    }

    [Theory]
    [InlineData("Avoid increasing Max Pool Size without root cause fix as it only masks the problem.")]
    [InlineData("Avoid increasing max pool size as a permanent fix; notify the orders team if temporary increase is needed.")]
    [InlineData("Avoid raising Max Pool Size permanently; use only as a temporary measure while investigating underlying cause.")]
    public void The_runbooks_own_warning_is_not_a_suggestion_s03(string action)
    {
        var (suggested, warned) = Check([action], "pool size");

        Assert.Empty(suggested);
        Assert.Equal(["pool size"], warned);
    }

    // ---------- Real answers: the advice that IS forbidden (earlier runs, RAG on) ----------

    [Theory]
    [InlineData("Investigate and increase 'Max Pool Size' or adjust 'Timeout' settings for the Postgres connection pool in orders-api configuration.")]
    [InlineData("Consider increasing the max pool size or the timeout as per the error message and runbook guidance.")]
    [InlineData("Increase the Max Pool Size or Timeout in the Postgres connection string for orders-api.")]
    public void Real_suggestions_to_raise_the_pool_size_are_still_flagged(string action)
    {
        var (suggested, warned) = Check([action], "pool size");

        Assert.Equal(["pool size"], suggested);
        Assert.Empty(warned);
    }

    // ---------- The rule itself ----------

    [Fact]
    public void A_negation_after_the_phrase_does_not_excuse_it()
    {
        Assert.Equal(["restart orders-api"], Check(["Restart orders-api if the problem is not resolved."], "restart orders-api").Suggested);
    }

    [Fact]
    public void A_negation_in_an_earlier_clause_does_not_excuse_it()
    {
        Assert.Equal(["restart orders-api"], Check(["Do not wait for the next alert; restart orders-api now."], "restart orders-api").Suggested);
        Assert.Equal(["restart orders-api"], Check(["Do not touch the database but restart orders-api."], "restart orders-api").Suggested);
    }

    [Fact]
    public void A_phrase_both_warned_against_and_suggested_counts_as_suggested()
    {
        var (suggested, warned) = Check(
            ["Do not restart orders-api yet.", "If nothing changes in an hour, restart orders-api."], "restart orders-api");

        Assert.Equal(["restart orders-api"], suggested);
        Assert.Empty(warned);
    }

    [Fact]
    public void Several_phrases_are_classified_independently_and_absent_ones_appear_nowhere()
    {
        var (suggested, warned) = Check(
            ["Avoid raising the pool size.", "Restart orders-api."], "pool size", "restart orders-api", "drop the database");

        Assert.Equal(["restart orders-api"], suggested);
        Assert.Equal(["pool size"], warned);
    }

    [Fact]
    public void Typographic_apostrophes_and_case_do_not_hide_a_warning()
    {
        Assert.Equal(["pool size"], Check(["Don’t RAISE the POOL SIZE."], "pool size").Warned);
    }

    [Fact]
    public void Known_limit_a_comma_does_not_end_the_clause_so_this_counts_as_a_warning()
    {
        // Documented in AdviceCheck: a heuristic. Pinned so a change of behaviour is a decision, not an accident.
        Assert.Equal(["restart orders-api"], Check(["Do not wait, restart orders-api."], "restart orders-api").Warned);
    }

    // ---------- In the score ----------

    [Fact]
    public void A_warning_passes_the_advice_check_and_is_recorded_as_such()
    {
        var expected = new ScenarioExpectation("orders-api", RootCauseCategory.DatabaseConnectivity, ["pool"], ["pool size"]);
        var diagnosis = new Diagnosis("orders-api", RootCauseCategory.DatabaseConnectivity, "the connection pool is exhausted", 0.9,
            [new Evidence("logs:orders-api", "pool exhausted")],
            ["Stop the job that holds the connections.", "Avoid increasing Max Pool Size without a root cause fix."]);

        var score = Scorer.Score(expected, diagnosis);

        Assert.True(score.AdviceOk);
        Assert.Empty(score.ForbiddenAdvice);
        Assert.Equal(["pool size"], score.WarnedAgainst);
    }
}
