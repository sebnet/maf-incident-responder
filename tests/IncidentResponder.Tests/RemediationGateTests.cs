using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;

namespace IncidentResponder.Tests;

/// <summary>
/// The last check before anything changes. A pure function of the proposal, the human's answer, the clock and what the
/// probe reads: no model. The rule under test is that an approval is never blanket permission.
/// </summary>
public sealed class RemediationGateTests
{
    private static readonly DateTimeOffset Proposed = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One instance for every test: a record compares its list of preconditions by reference, so two separately built
    // proposals are never equal even when every value is.
    private static readonly RemediationProposal Original = new(
        RemediationAction.ClearFault,
        "catalog-api",
        RemediationCatalog.RiskOf(RemediationAction.ClearFault),
        "The errors come from an active fault in catalog-api.",
        [new Precondition("fault-active", "catalog-api", "true")],
        Proposed + Ttl);

    private static StubRemediationProbe Unchanged() => new StubRemediationProbe().With("fault-active", "catalog-api", "true");

    private static FixedTimeProvider After(TimeSpan elapsed) => new(Proposed + elapsed);

    private static Task<GateResult> Evaluate(ApprovalDecision decision, StubRemediationProbe probe, TimeSpan? elapsed = null) =>
        RemediationGate.EvaluateAsync(Original, decision, probe, After(elapsed ?? TimeSpan.FromMinutes(2)), Ct);

    private static readonly ApprovalDecision Approve = new(ApprovalChoice.Approve);

    // ---- what the human answered ----

    [Fact]
    public async Task Clears_an_approved_fresh_proposal_whose_preconditions_still_hold()
    {
        var result = await Evaluate(Approve, Unchanged());

        Assert.Null(result.Stopped);
        Assert.Same(Original, result.Cleared);
    }

    [Fact]
    public async Task A_rejection_stops_the_run_and_the_system_is_not_read()
    {
        var probe = Unchanged();

        var result = await Evaluate(new ApprovalDecision(ApprovalChoice.Reject, Comment: "wrong service"), probe);

        Assert.Equal(RemediationStatus.Rejected, result.Stopped);
        Assert.Null(result.Cleared);
        Assert.Contains("wrong service", result.Detail, StringComparison.Ordinal);
        Assert.Empty(probe.Reads);
    }

    [Fact]
    public async Task Modify_swaps_in_the_other_action_with_its_own_risk_and_keeps_target_expiry_and_preconditions()
    {
        var result = await Evaluate(new ApprovalDecision(ApprovalChoice.Modify, RemediationAction.RestartService), Unchanged());

        var cleared = Assert.IsType<RemediationProposal>(result.Cleared);
        Assert.Equal(RemediationAction.RestartService, cleared.Action);
        Assert.Equal(RemediationCatalog.RiskOf(RemediationAction.RestartService), cleared.Risk); // describes what will run
        Assert.Contains("from ClearFault to RestartService", cleared.Rationale, StringComparison.Ordinal);
        Assert.Equal(Original.Target, cleared.Target);
        Assert.Equal(Original.ExpiresAt, cleared.ExpiresAt); // the clock keeps running from the original proposal
        Assert.Equal(Original.Preconditions, cleared.Preconditions);
    }

    [Fact]
    public async Task Modify_to_the_same_action_changes_nothing()
    {
        var result = await Evaluate(new ApprovalDecision(ApprovalChoice.Modify, RemediationAction.ClearFault), Unchanged());

        Assert.Same(Original, result.Cleared);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(99)]
    public async Task Modify_without_an_allowed_action_runs_nothing(int? action)
    {
        var probe = Unchanged();

        var result = await Evaluate(new ApprovalDecision(ApprovalChoice.Modify, (RemediationAction?)action), probe);

        Assert.Null(result.Cleared);
        Assert.NotNull(result.Stopped);
        Assert.Empty(probe.Reads);
    }

    [Fact]
    public async Task An_answer_that_is_not_a_known_choice_runs_nothing()
    {
        var result = await Evaluate(new ApprovalDecision((ApprovalChoice)99), Unchanged());

        Assert.Null(result.Cleared);
        Assert.NotNull(result.Stopped);
    }

    // ---- time ----

    [Fact]
    public async Task An_approval_after_the_expiry_runs_nothing_and_the_system_is_not_read()
    {
        var probe = Unchanged(); // the world did not change: only the clock says no

        var result = await Evaluate(Approve, probe, elapsed: Ttl + TimeSpan.FromSeconds(1));

        Assert.Equal(RemediationStatus.Expired, result.Stopped);
        Assert.Null(result.Cleared);
        Assert.Empty(probe.Reads);
    }

    [Fact]
    public async Task An_approval_exactly_at_the_expiry_is_still_valid()
    {
        var result = await Evaluate(Approve, Unchanged(), elapsed: Ttl);

        Assert.Null(result.Stopped);
    }

    [Fact]
    public async Task A_modified_proposal_expires_with_the_original_clock()
    {
        var result = await Evaluate(
            new ApprovalDecision(ApprovalChoice.Modify, RemediationAction.RestartService), Unchanged(), elapsed: Ttl + TimeSpan.FromMinutes(1));

        Assert.Equal(RemediationStatus.Expired, result.Stopped);
    }

    // ---- drift ----

    [Fact]
    public async Task A_precondition_that_changed_inside_the_window_runs_nothing()
    {
        // Someone cleared the fault by hand two minutes after the proposal.
        var probe = new StubRemediationProbe().With("fault-active", "catalog-api", "false");

        var result = await Evaluate(Approve, probe);

        Assert.Equal(RemediationStatus.Drifted, result.Stopped);
        Assert.Null(result.Cleared);
        Assert.Contains("'true' when proposed and is 'false' now", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_precondition_that_cannot_be_read_counts_as_drift_not_as_fine()
    {
        var result = await Evaluate(Approve, new StubRemediationProbe()); // nothing scripted: the read returns null

        Assert.Equal(RemediationStatus.Drifted, result.Stopped);
        Assert.Contains("cannot be confirmed", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_probe_that_throws_counts_as_drift_not_as_a_crash()
    {
        var result = await Evaluate(Approve, new StubRemediationProbe().Failing("fault-active", "catalog-api"));

        Assert.Equal(RemediationStatus.Drifted, result.Stopped);
        Assert.Contains("HttpRequestException", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_is_not_swallowed_as_drift()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RemediationGate.EvaluateAsync(Original, Approve, new CancellingProbe(), After(TimeSpan.FromMinutes(1)), cancelled.Token));
    }

    private sealed class CancellingProbe : IRemediationProbe
    {
        public Task<string?> ReadAsync(string signal, string target, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<string?>("true");
        }
    }
}
