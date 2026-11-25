using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Evals;
using IncidentResponder.Tests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IncidentResponder.Tests;

/// <summary>
/// The oracle experiment: the agent is given the scenario's expected runbook sections instead of a search, to tell a
/// search problem from a model problem. A measurement tool, so these tests also pin the guard rails around it.
/// </summary>
public sealed class OracleModeTests : IDisposable
{
    private const string PoolMitigation = "orders-api-postgres-pool-exhausted / Mitigation";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "runbooks-" + Guid.NewGuid().ToString("N"));

    public OracleModeTests()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "orders-api-postgres-pool-exhausted.md"), """
            # orders-api: Postgres connection pool exhausted

            ## Signals

            - Npgsql timeouts waiting for a connection. Pool usage at its maximum.

            ## Mitigation

            - Stop the job holding the connections.
            - **Don't** just raise Max Pool Size.
            """);
        File.WriteAllText(Path.Combine(_directory, "orders-api-high-latency.md"), """
            # orders-api slow, no errors

            ## Signals

            - Alert: p95 latency above 1500 ms. Error rate flat.
            """);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Scenario ScenarioWith(string id, IReadOnlyList<string>? relevant) =>
        new(id, "t", "ready", new ScenarioInjection("orders-api", default), 1, new ScenarioAlert("orders-api", "s", "d"),
            new ScenarioExpectation("orders-api", RootCauseCategory.DatabaseConnectivity, ["pool"], null, relevant));

    // ---------- Section lookup ----------

    [Fact]
    public async Task Sections_are_found_by_runbook_and_heading_in_the_order_asked_ignoring_case()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);

        var sections = search.GetSections([PoolMitigation.ToUpperInvariant(), "orders-api-high-latency / Signals"]);

        Assert.Equal(["Mitigation", "Signals"], sections.Select(s => s.Section));
        Assert.Contains("Don't", sections[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_section_name_that_matches_nothing_is_an_error_that_lists_what_exists()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);

        var ex = Assert.Throws<ArgumentException>(() => search.GetSections(["orders-api-postgres-pool-exhausted / Mitigations"]));

        Assert.Contains(PoolMitigation, ex.Message, StringComparison.Ordinal); // so the typo is easy to see
    }

    // ---------- The provider ----------

    [Fact]
    public async Task The_oracle_gives_the_named_sections_whatever_the_question_and_records_them()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);
        List<IReadOnlyList<RunbookHit>> searches = [];
        var chat = new FakeChatClient().EnqueueText("done");
        var agent = OnCallAssistant.Create(
            chat, new TelemetryTools(new StubTelemetryQuery(), TimeProvider.System),
            new ToolCallMiddleware(NullLogger<ToolCallMiddleware>.Instance, Options.Create(new BudgetOptions())),
            contextProvider: search.CreateOracleContextProvider([PoolMitigation], onSearch: searches.Add));

        await agent.RunAsync("something that shares no word with any runbook", cancellationToken: Ct);

        var sent = string.Join("\n", chat.Requests.Single().Select(m => m.Text));
        Assert.Contains("Don't", sent, StringComparison.Ordinal);                                   // the Mitigation text arrived
        Assert.Contains("SourceDocName: orders-api-postgres-pool-exhausted", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("orders-api-high-latency", sent, StringComparison.Ordinal);            // and nothing else
        Assert.Equal("Mitigation", Assert.Single(Assert.Single(searches)).Section);
    }

    [Fact]
    public async Task A_typo_in_the_oracle_sections_fails_when_the_provider_is_built_not_in_the_middle_of_a_run()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);

        Assert.Throws<ArgumentException>(() => search.CreateOracleContextProvider(["orders-api-postgres-pool-exhausted / Nope"]));
    }

    [Fact]
    public async Task A_run_in_oracle_mode_uses_the_given_sections_and_leaves_the_normal_search_alone_when_none_are_given()
    {
        using var search = await RunbookSearch.LoadAsync(new HashingEmbeddingGenerator(), _directory, Ct);
        const string Json = """
            { "rootCauseService": "orders-api", "category": "DatabaseConnectivity", "rootCause": "pool", "confidence": 0.9,
              "evidence": [ { "source": "logs:orders-api", "summary": "pool" } ], "suggestedActions": [] }
            """;
        var chat = new FakeChatClient().EnqueueText(Json).EnqueueText(Json);
        var context = new EvalContext(chat, new StubTelemetryQuery(), TimeProvider.System, Options.Create(new BudgetOptions()),
            NullLoggerFactory.Instance, Runbooks: search, Oracle: true);
        var alert = new Alert("orders-api", "p95_latency", "p95 latency above 1500 ms", DateTimeOffset.UnixEpoch);
        List<RunbookHit> oracleHits = [], searchHits = [];

        // The alert is about latency, so the normal search would return the latency runbook. The oracle ignores that.
        await DiagnosisRun.RunAsync(context, alert, DateTimeOffset.UnixEpoch, Ct, oracleHits, [PoolMitigation]);
        await DiagnosisRun.RunAsync(context, alert, DateTimeOffset.UnixEpoch, Ct, searchHits);

        Assert.Equal([PoolMitigation], oracleHits.Select(h => $"{h.RunbookName} / {h.Section}"));
        Assert.Contains(searchHits, h => h.RunbookName == "orders-api-high-latency");
    }

    // ---------- Guard rails ----------

    [Fact]
    public void Oracle_mode_can_start_with_an_oracle_phase_runbooks_and_sections_in_every_scenario()
    {
        Assert.Null(OracleMode.Check("phase-2-oracle", [ScenarioWith("s03", [PoolMitigation])], runbooksConfigured: true));
    }

    [Fact]
    public void Oracle_mode_refuses_a_phase_name_that_could_be_mistaken_for_a_normal_run()
    {
        var error = OracleMode.Check("phase-2-rag", [ScenarioWith("s03", [PoolMitigation])], runbooksConfigured: true);

        Assert.NotNull(error);
        Assert.Contains("oracle", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Oracle_mode_refuses_to_start_without_runbooks()
    {
        Assert.Contains("RunbooksPath", OracleMode.Check("phase-2-oracle", [ScenarioWith("s03", [PoolMitigation])], runbooksConfigured: false), StringComparison.Ordinal);
    }

    [Fact]
    public void Oracle_mode_names_the_scenarios_that_have_no_relevant_sections()
    {
        var error = OracleMode.Check("phase-2-oracle", [ScenarioWith("s03", [PoolMitigation]), ScenarioWith("s09", null), ScenarioWith("s10", [])], runbooksConfigured: true);

        Assert.Contains("s09", error, StringComparison.Ordinal);
        Assert.Contains("s10", error, StringComparison.Ordinal);
        Assert.DoesNotContain("s03", error, StringComparison.Ordinal);
    }
}
