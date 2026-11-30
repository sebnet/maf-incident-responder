using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Tests;

/// <summary>
/// The triage step: what the model is sent (prompt, schema) and what plain code does with its answer (TriageValidator).
/// The validator tests need no model at all: it is a pure function.
/// </summary>
public sealed class TriageTests
{
    private static readonly Alert OrdersErrors = InvestigationWorkflowTests.OrdersErrors;

    private static readonly Alert CatalogErrors = new(
        "catalog-api", "error_rate", "catalog-api error rate above 5%", new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Hypothesis H(InvestigatorKind kind, string service, string statement = "something is wrong") => new(kind, service, statement);

    // ---- the model side ----

    [Fact]
    public async Task Sends_the_alert_the_service_map_and_the_hypothesis_schema_without_tools()
    {
        var chat = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.TriageJson);

        await TriageAgent.ProposeAsync(TriageAgent.Create(chat), OrdersErrors, Ct);

        var user = Assert.Single(chat.Requests[0], m => m.Role == ChatRole.User);
        Assert.Equal(TriageAgent.Request(OrdersErrors), user.Text);

        // The prompt lists the services the validator knows: one source of truth.
        foreach (var service in ServiceMap.Services)
        {
            Assert.Contains(service, TriageAgent.Instructions, StringComparison.Ordinal);
        }

        Assert.Empty(chat.Options[0]?.Tools ?? []);
        var schema = Assert.IsType<ChatResponseFormatJson>(chat.Options[0]?.ResponseFormat).Schema!.Value.GetRawText();
        Assert.Contains("hypotheses", schema, StringComparison.Ordinal);
        Assert.Contains("Dependencies", schema, StringComparison.Ordinal); // enum names reach the model as strings
    }

    [Fact]
    public async Task Each_triage_starts_from_a_fresh_session()
    {
        var chat = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.TriageJson).EnqueueText(InvestigationWorkflowTests.TriageJson);
        var agent = TriageAgent.Create(chat);

        await TriageAgent.ProposeAsync(agent, OrdersErrors, Ct);
        await TriageAgent.ProposeAsync(agent, CatalogErrors, Ct);

        Assert.DoesNotContain(chat.Requests[1], m => m.Text.Contains(OrdersErrors.Description, StringComparison.Ordinal));
        Assert.DoesNotContain(chat.Requests[1], m => m.Role == ChatRole.Assistant);
    }

    // ---- the code side ----

    [Fact]
    public void Drops_hypotheses_about_services_that_do_not_exist_or_are_never_a_root_cause()
    {
        var cleaned = TriageValidator.Clean(CatalogErrors,
        [
            H(InvestigatorKind.Application, "payments-api"), // invented
            H(InvestigatorKind.Resources, "loadgen"),        // synthetic traffic
            H(InvestigatorKind.Application, "catalog-api"),
        ]);

        var only = Assert.Single(cleaned);
        Assert.Equal(("catalog-api", InvestigatorKind.Application), (only.Service, only.Kind));
    }

    [Fact]
    public void Normalizes_service_names_and_removes_duplicates()
    {
        var cleaned = TriageValidator.Clean(CatalogErrors,
        [
            H(InvestigatorKind.Application, "  Catalog-API ", "  first  "),
            H(InvestigatorKind.Application, "catalog-api", "second"),
        ]);

        var only = Assert.Single(cleaned);
        Assert.Equal("catalog-api", only.Service);
        Assert.Equal("first", only.Statement); // first wins, trimmed
    }

    [Fact]
    public void Drops_hypotheses_with_an_empty_statement()
    {
        var cleaned = TriageValidator.Clean(CatalogErrors, [H(InvestigatorKind.Application, "catalog-api", "   ")]);

        // Nothing usable left: falls back to the alerting service, not to an empty list.
        var fallback = Assert.Single(cleaned);
        Assert.Equal(InvestigatorKind.Application, fallback.Kind);
        Assert.NotEqual("   ", fallback.Statement);
    }

    [Fact]
    public void Adds_a_dependencies_hypothesis_when_the_alerting_service_calls_others_and_the_model_missed_it()
    {
        // The model only suspects orders-api itself; code still makes sure its callee is checked.
        var cleaned = TriageValidator.Clean(OrdersErrors, [H(InvestigatorKind.Application, "orders-api")]);

        Assert.Equal(
            [(InvestigatorKind.Dependencies, "catalog-api"), (InvestigatorKind.Application, "orders-api")],
            cleaned.Select(h => (h.Kind, h.Service)));
    }

    [Fact]
    public void Drops_hypotheses_of_kinds_no_investigator_can_check_yet()
    {
        // Database is a valid kind, but nothing in our tools can look at connection pools: it would be work nobody does.
        var cleaned = TriageValidator.Clean(OrdersErrors, [H(InvestigatorKind.Database, "orders-api"), H(InvestigatorKind.Resources, "catalog-api")]);

        Assert.All(cleaned, h => Assert.Contains(h.Kind, Investigators.Available));
        Assert.Equal((InvestigatorKind.Dependencies, "catalog-api"), (cleaned[0].Kind, cleaned[0].Service)); // the dependency check remains
    }

    [Fact]
    public void The_prompt_lists_the_kinds_that_can_be_checked()
    {
        foreach (var kind in Investigators.Available)
        {
            Assert.Contains(kind.ToString(), TriageAgent.Instructions, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Keeps_the_models_wording_when_it_already_proposed_the_dependency_check()
    {
        var cleaned = TriageValidator.Clean(OrdersErrors, [H(InvestigatorKind.Dependencies, "catalog-api", "catalog returns 500s")]);

        var only = Assert.Single(cleaned);
        Assert.Equal("catalog returns 500s", only.Statement);
    }

    [Fact]
    public void Does_not_invent_a_dependencies_hypothesis_for_a_service_that_calls_nothing()
    {
        var cleaned = TriageValidator.Clean(CatalogErrors, [H(InvestigatorKind.Application, "catalog-api")]);

        Assert.DoesNotContain(cleaned, h => h.Kind == InvestigatorKind.Dependencies);
    }

    [Fact]
    public void An_empty_or_missing_answer_falls_back_to_the_alerting_service()
    {
        foreach (IEnumerable<Hypothesis>? proposed in new IEnumerable<Hypothesis>?[] { null, [] })
        {
            var cleaned = TriageValidator.Clean(CatalogErrors, proposed);

            var fallback = Assert.Single(cleaned);
            Assert.Equal((InvestigatorKind.Application, "catalog-api"), (fallback.Kind, fallback.Service));
        }
    }

    [Fact]
    public void An_unknown_alerting_service_still_gets_investigated()
    {
        var unknown = CatalogErrors with { Service = "payments-api" };

        var fallback = Assert.Single(TriageValidator.Clean(unknown, null));

        Assert.Equal("payments-api", fallback.Service); // the investigator agent decides what to do with it
    }

    [Fact]
    public void Puts_the_required_dependency_check_first_whatever_the_model_listed_first()
    {
        var cleaned = TriageValidator.Clean(OrdersErrors,
        [
            H(InvestigatorKind.Application, "orders-api"),
            H(InvestigatorKind.Application, "catalog-api"),
        ]);

        // Required checks come first, so the cap (which only bites once more kinds exist) can never drop them.
        Assert.Equal(InvestigatorKind.Dependencies, cleaned[0].Kind);
        Assert.True(cleaned.Count <= TriageValidator.MaxHypotheses);
    }
}
