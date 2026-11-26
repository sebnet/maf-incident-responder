using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Evals;
using IncidentResponder.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>The search judged apart from the answer: which runbook sections each run was given, and whether they were the expected ones.</summary>
public sealed class RetrievalScoringTests : IDisposable
{
    private const string PoolMitigation = "orders-api-postgres-pool-exhausted / Mitigation";

    private static readonly ScenarioExpectation Expected =
        new("orders-api", RootCauseCategory.DatabaseConnectivity, ["pool"], ["pool size"], [PoolMitigation]);

    private static readonly Diagnosis Answer =
        new("orders-api", RootCauseCategory.DatabaseConnectivity, "the connection pool is exhausted", 0.9,
            [new Evidence("logs:orders-api", "pool exhausted")], ["Find the job holding connections"]);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "runbooks-" + Guid.NewGuid().ToString("N"));

    public RetrievalScoringTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Score Scored(IReadOnlyList<RetrievedSection>? retrieved, ScenarioExpectation? expected = null) =>
        Scorer.Score(expected ?? Expected, Answer, retrieved: retrieved);

    // ---------- Scorer ----------

    [Fact]
    public void The_search_hits_when_the_expected_section_was_given_to_the_agent()
    {
        var score = Scored([new("orders-api-high-latency", "Signals", 0.6), new("orders-api-postgres-pool-exhausted", "Mitigation", 0.5)]);

        Assert.True(score.RetrievalHit);
        Assert.Empty(score.MissingSections);
    }

    [Fact]
    public void The_search_misses_when_only_other_sections_of_the_runbook_came_back_and_the_missing_one_is_named()
    {
        // The Phase 2 finding: the pool runbook's Signals section came back, its Mitigation (the "don't" advice) did not.
        var score = Scored([new("orders-api-postgres-pool-exhausted", "Signals", 0.6)]);

        Assert.False(score.RetrievalHit);
        Assert.Equal([PoolMitigation], score.MissingSections);
    }

    [Fact]
    public void A_search_that_returned_nothing_is_a_miss_and_no_search_at_all_is_not_applicable()
    {
        Assert.False(Scored([]).RetrievalHit);   // RAG on, nothing came back
        Assert.Null(Scored(null).RetrievalHit);  // RAG off: retrieval does not apply
    }

    [Fact]
    public void Retrieval_is_not_scored_for_a_scenario_that_names_no_relevant_section()
    {
        var withoutSections = Expected with { RelevantSections = null };

        Assert.Null(Scored([new("orders-api-high-latency", "Signals", 0.6)], withoutSections).RetrievalHit);
    }

    [Fact]
    public void The_section_match_ignores_case_and_does_not_change_the_answers_score()
    {
        var score = Scored([new("Orders-API-Postgres-Pool-Exhausted", "MITIGATION", null)]);

        Assert.True(score.RetrievalHit);
        Assert.True(score.AllCorrect); // retrieval is a separate score
    }

    // ---------- Record and summary ----------

    [Fact]
    public void The_summary_counts_hits_over_the_runs_where_retrieval_applies_and_shows_a_dash_when_it_applies_to_none()
    {
        var at = DateTimeOffset.UnixEpoch;
        RunRecord Run(int rep, bool? hit) =>
            new(at, "p", "s03-db-pool-exhaustion", rep, "m", "c", "1", at, at, 1, Answer, Scored(hit is null ? null : hit.Value ? [new("orders-api-postgres-pool-exhausted", "Mitigation", 0.5)] : []), null, null, null, null);

        var withRag = Summary.ToMarkdown([Run(1, true), Run(2, false), Run(3, false)]);
        var ragOff = Summary.ToMarkdown([Run(1, null), Run(2, null)]);

        Assert.Contains("| Retrieval hit |", withRag, StringComparison.Ordinal);
        Assert.Contains("| 1/3 |", Assert.Single(withRag.Split('\n'), l => l.StartsWith("| s03", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("| - |", Assert.Single(ragOff.Split('\n'), l => l.StartsWith("| s03", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_console_line_of_a_run_shows_what_the_search_returned_and_names_a_miss()
    {
        var at = DateTimeOffset.UnixEpoch;
        var retrieved = new RetrievedSection[] { new("orders-api-high-latency", "Signals", 0.6) };
        var record = new RunRecord(at, "p", "s03-db-pool-exhaustion", 1, "m", "c", "1", at, at, 1, Answer, Scored(retrieved),
            new RunMetrics(1000, null, 100, null, 2, 1, ["get_error_logs"], 0, 0), null, null, null, retrieved);

        var line = EvalRunner.Describe(record);

        Assert.Contains("retrieval MISS (" + PoolMitigation + ")", line, StringComparison.Ordinal);
        Assert.Contains("orders-api-high-latency / Signals", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_console_line_says_nothing_about_retrieval_when_rag_is_off()
    {
        var at = DateTimeOffset.UnixEpoch;
        var record = new RunRecord(at, "p", "s03-db-pool-exhaustion", 1, "m", "c", "1", at, at, 1, Answer, Scored(null),
            new RunMetrics(1000, null, 100, null, 2, 1, ["get_error_logs"], 0, 0), null, null, null);

        Assert.DoesNotContain("retrieval", EvalRunner.Describe(record), StringComparison.Ordinal);
    }

    [Fact]
    public void The_repo_scenarios_name_their_relevant_sections()
    {
        var scenarios = ScenarioLoader.LoadReady(Path.Combine(RepoInfo.FindRoot(AppContext.BaseDirectory), "evals", "scenarios"));

        // s03 names Signals as well as Mitigation: the first oracle run gave only Mitigation and the category came out wrong
        // in 3 of 3 runs (see docs/notes/oracle-retrieval-experiment.md).
        Assert.Equal(
            ["orders-api-postgres-pool-exhausted / Signals", PoolMitigation],
            Assert.Single(scenarios, s => s.Id.StartsWith("s03", StringComparison.Ordinal)).Expected.RelevantSections);
        Assert.Equal(["orders-api-5xx-from-catalog-api / Mitigation"], Assert.Single(scenarios, s => s.Id.StartsWith("s01", StringComparison.Ordinal)).Expected.RelevantSections);
        Assert.NotEmpty(Assert.Single(scenarios, s => s.Id.StartsWith("s02", StringComparison.Ordinal)).Expected.RelevantSections!);
    }

    // ---------- The runner collects what the search returned ----------

    [Fact]
    public async Task A_run_collects_the_sections_the_search_returned_so_the_record_can_keep_them()
    {
        await File.WriteAllTextAsync(Path.Combine(_directory, "orders-api-postgres-pool-exhausted.md"), """
            # orders-api: Postgres connection pool exhausted

            ## Signals

            - Npgsql timeouts waiting for a connection. Pool usage at its maximum.

            ## Mitigation

            - Stop the job holding the connections.
            """, TestContext.Current.CancellationToken);
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, TestContext.Current.CancellationToken);
        var chat = new FakeChatClient().EnqueueText("""
            { "rootCauseService": "orders-api", "category": "DatabaseConnectivity", "rootCause": "pool", "confidence": 0.9,
              "evidence": [ { "source": "logs:orders-api", "summary": "pool exhausted" } ], "suggestedActions": [] }
            """);
        var context = new EvalContext(chat, new StubTelemetryQuery(), TimeProvider.System, Options.Create(new BudgetOptions()), NullLoggerFactory.Instance, Runbooks: search);
        var alert = new Alert("orders-api", "error_rate", "Npgsql timeouts, connection pool at its maximum", DateTimeOffset.UnixEpoch);
        List<RunbookHit> retrieved = [];

        await DiagnosisRun.RunAsync(context, alert, DateTimeOffset.UnixEpoch, TestContext.Current.CancellationToken, retrieved);

        Assert.NotEmpty(retrieved);
        Assert.Equal("orders-api-postgres-pool-exhausted", retrieved[0].RunbookName);
    }
}
