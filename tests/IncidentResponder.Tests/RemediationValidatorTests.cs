using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;

namespace IncidentResponder.Tests;

/// <summary>
/// What plain code does with the remediation model's suggestion. A pure function: no model, a stopped clock.
/// </summary>
public sealed class RemediationValidatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    private static readonly FixedTimeProvider Clock = new(Now);

    private static readonly IReadOnlyList<Precondition> Observed = [new(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", "true")];

    private static Diagnosis Diagnose(string service = "catalog-api", RootCauseCategory category = RootCauseCategory.ApplicationError) =>
        new(service, category, "catalog-api fails 60% of its requests", 0.9, [], []);

    private static RemediationSuggestion Suggest(
        RemediationAction? action = RemediationAction.RestartService,
        string target = "catalog-api",
        string risk = "Requests in flight may fail once.",
        string rationale = "A restart returns catalog-api to a clean state.") =>
        new(action, target, risk, rationale);

    private static (bool Built, RemediationProposal? Proposal, string Reason) Build(
        Diagnosis? diagnosis = null, RemediationSuggestion? suggestion = null, IReadOnlyList<Precondition>? observed = null, bool noSuggestion = false)
    {
        var built = RemediationValidator.TryBuild(
            diagnosis ?? Diagnose(), noSuggestion ? null : suggestion ?? Suggest(), observed ?? Observed, Clock, Ttl, out var proposal, out var reason);
        return (built, proposal, reason);
    }

    [Fact]
    public void Builds_a_proposal_that_expires_one_time_to_live_after_now()
    {
        var (built, proposal, _) = Build(suggestion: Suggest(target: "  Catalog-API ", risk: "  a risk ", rationale: " a rationale "));

        Assert.True(built);
        Assert.Equal(RemediationAction.RestartService, proposal!.Action);
        Assert.Equal("catalog-api", proposal.Target); // canonical name, whatever the model wrote
        Assert.Equal("a risk", proposal.Risk);
        Assert.Equal("a rationale", proposal.Rationale);
        Assert.Equal(Observed, proposal.Preconditions);
        Assert.Equal(Now + Ttl, proposal.ExpiresAt);
    }

    [Fact]
    public void Makes_no_proposal_when_the_model_suggests_no_action()
    {
        var (built, proposal, reason) = Build(suggestion: Suggest(action: null));

        Assert.False(built);
        Assert.Null(proposal);
        Assert.Contains("No allowed action", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Makes_no_proposal_when_there_is_no_suggestion_at_all()
    {
        var (built, _, _) = Build(noSuggestion: true);

        Assert.False(built);
    }

    [Fact]
    public void Makes_no_proposal_for_an_unknown_diagnosis_even_when_the_model_suggests_one()
    {
        var (built, _, reason) = Build(diagnosis: Diagnose(category: RootCauseCategory.Unknown));

        Assert.False(built);
        Assert.Contains("Unknown", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_an_action_outside_the_allowed_set()
    {
        var (built, _, reason) = Build(suggestion: Suggest(action: (RemediationAction)99));

        Assert.False(built);
        Assert.Contains("not an allowed action", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("payments-api")] // invented
    [InlineData("loadgen")]      // synthetic traffic, never a target
    [InlineData("")]
    public void Refuses_a_target_that_is_not_a_service_of_the_system(string target)
    {
        var (built, _, reason) = Build(suggestion: Suggest(target: target));

        Assert.False(built);
        Assert.Contains("not a service", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_to_act_on_the_service_that_only_shows_the_symptom()
    {
        // The alert was on orders-api, the diagnosis blames catalog-api: the action must not run against orders-api.
        var (built, _, reason) = Build(suggestion: Suggest(action: RemediationAction.RestartService, target: "orders-api"));

        Assert.False(built);
        Assert.Contains("root cause", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "a rationale")]
    [InlineData("a risk", "   ")]
    public void Refuses_a_proposal_without_its_risk_or_its_rationale(string risk, string rationale)
    {
        var (built, _, _) = Build(suggestion: Suggest(risk: risk, rationale: rationale));

        Assert.False(built);
    }

    [Fact]
    public void Refuses_a_proposal_with_nothing_to_recheck()
    {
        var (built, _, reason) = Build(observed: []);

        Assert.False(built);
        Assert.Contains("precondition", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Rejects_a_time_to_live_that_is_not_positive(int minutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RemediationValidator.TryBuild(Diagnose(), Suggest(), Observed, Clock, TimeSpan.FromMinutes(minutes), out _, out _));
    }
}
