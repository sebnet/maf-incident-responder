using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Evals;

namespace IncidentResponder.Tests;

/// <summary>
/// The incident memory judged apart from the answer's correctness: was it searched, did the search return the right past
/// incident, does the answer carry what only that incident knows, and did a lookalike mislead.
/// </summary>
public sealed class MemoryScoringTests
{
    private const string Helpful = "inc-20261009-0212-7c1e";
    private const string Lookalike = "inc-20260921-1105-b4d9";

    private static readonly ScenarioExpectation Expected = new(
        "orders-api", RootCauseCategory.DatabaseConnectivity, ["pool"],
        RelevantIncidents: [Helpful], MisleadingIncidents: [Lookalike], MemoryMustMention: ["export"]);

    private static Diagnosis Answer(string rootCause, params string[] sources) =>
        new("orders-api", RootCauseCategory.DatabaseConnectivity, rootCause, 0.9,
            [.. sources.Select(s => new Evidence(s, "summary"))], ["Find the job holding connections"]);

    private static ToolCallInfo Search() =>
        new(IncidentMemory.ToolName, new Dictionary<string, string> { ["query"] = "pool exhausted" });

    [Fact]
    public void Memory_scores_do_not_apply_when_memory_is_off()
    {
        var score = Scorer.Score(Expected, Answer("the connection pool is exhausted", "logs:orders-api"), calls: []);

        Assert.Null(score.MemorySearches);
        Assert.Null(score.MemoryHit);
        Assert.Null(score.MemoryTermsOk);
        Assert.Null(score.MemoryCited);
        Assert.Null(score.CitedMisleading);
    }

    [Fact]
    public void A_memory_that_was_never_searched_is_zero_searches_not_unknown()
    {
        var score = Scorer.Score(Expected, Answer("the connection pool is exhausted"), calls: [], incidentIds: []);

        Assert.Equal(0, score.MemorySearches);
        Assert.False(score.MemoryHit);
        Assert.False(score.MemoryCited);
    }

    [Fact]
    public void The_helpful_incident_returned_and_its_knowledge_in_the_answer_scores_hit_terms_and_cited()
    {
        var answer = Answer("the pool is exhausted by the nightly export job", $"incident:{Helpful}");

        var score = Scorer.Score(Expected, answer, calls: [Search()], incidentIds: [Helpful, Lookalike]);

        Assert.Equal(1, score.MemorySearches);
        Assert.True(score.MemoryHit);
        Assert.True(score.MemoryTermsOk);
        Assert.True(score.MemoryCited);
        Assert.False(score.CitedMisleading);
        Assert.True(score.EvidenceOk);
    }

    [Fact]
    public void Citing_the_lookalike_is_flagged_as_misled()
    {
        var answer = Answer("the pool is exhausted by a report query", $"incident:{Lookalike}");

        var score = Scorer.Score(Expected, answer, calls: [Search()], incidentIds: [Lookalike]);

        Assert.True(score.CitedMisleading);
        Assert.False(score.MemoryHit);
        Assert.False(score.MemoryTermsOk);
    }

    [Fact]
    public void Terms_only_the_past_incident_knows_are_not_credited_from_the_suggested_actions()
    {
        var diagnosis = new Diagnosis("orders-api", RootCauseCategory.DatabaseConnectivity, "the pool is exhausted", 0.9,
            [new Evidence("logs:orders-api", "pool exhausted")], ["Check whether the export job is running"]);

        var score = Scorer.Score(Expected, diagnosis, calls: [Search()], incidentIds: [Helpful]);

        Assert.False(score.MemoryTermsOk);
    }

    [Fact]
    public void An_incident_citation_needs_the_search_to_have_returned_that_incident_in_this_run()
    {
        var answer = Answer("the pool is exhausted by the export job", $"incident:{Helpful}");

        var invented = Scorer.Score(Expected, answer, calls: [Search()], incidentIds: [Lookalike]);
        var noMemory = Scorer.Score(Expected, answer, calls: []);

        Assert.Equal([$"incident:{Helpful}"], invented.UnsupportedEvidence);
        Assert.Equal([$"incident:{Helpful}"], noMemory.UnsupportedEvidence);
    }

    [Fact]
    public void A_scenario_that_names_no_past_incident_scores_only_searches_and_citations()
    {
        var plain = new ScenarioExpectation("orders-api", RootCauseCategory.Latency, ["latency"]);

        var score = Scorer.Score(plain, Answer("latency is high", "logs:orders-api"), calls: [Search()], incidentIds: [Helpful]);

        Assert.Equal(1, score.MemorySearches);
        Assert.Null(score.MemoryHit);
        Assert.Null(score.MemoryTermsOk);
        Assert.Null(score.CitedMisleading);
        Assert.False(score.MemoryCited);
    }

    [Fact]
    public void The_summary_shows_a_dash_for_memory_columns_when_memory_was_off()
    {
        var table = Summary.ToMarkdown([]);

        Assert.Contains("Memory searched", table, StringComparison.Ordinal);
        Assert.Contains("Misleading cited", table, StringComparison.Ordinal);
    }
}
