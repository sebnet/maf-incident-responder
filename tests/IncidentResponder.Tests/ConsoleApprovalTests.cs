using IncidentResponder.Cli;
using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;

namespace IncidentResponder.Tests;

/// <summary>
/// The question a person sees and how their typing becomes a decision. The rule under test: only an explicit approve
/// approves. Everything else, including silence, rejects.
/// </summary>
public sealed class ConsoleApprovalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly RemediationProposal Proposal = new(
        RemediationAction.RestartService,
        "catalog-api",
        "The service is unavailable while it restarts.",
        "A restart returns catalog-api to a clean state.",
        [new Precondition(RemediationSignals.ErrorRateAbove5Percent, "catalog-api", "true")],
        Now + TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(41));

    private static async Task<(ApprovalDecision Decision, string Shown)> Ask(string typed, DateTimeOffset? now = null)
    {
        var output = new StringWriter();
        var decision = await ConsoleApproval.AskAsync(Proposal, new FixedTimeProvider(now ?? Now), new StringReader(typed), output, Ct);
        return (decision, output.ToString());
    }

    [Theory]
    [InlineData("a")]
    [InlineData("A")]
    [InlineData("approve")]
    [InlineData("  Approve  ")]
    public async Task An_explicit_approve_approves(string typed)
    {
        var (decision, _) = await Ask($"{typed}\n\n");

        Assert.Equal(ApprovalChoice.Approve, decision.Choice);
    }

    [Theory]
    [InlineData("r")]
    [InlineData("reject")]
    [InlineData("")]
    [InlineData("y")]       // a typo is not an approval
    [InlineData("yes")]
    [InlineData("approved?")]
    public async Task Anything_else_rejects(string typed)
    {
        var (decision, _) = await Ask($"{typed}\n\n");

        Assert.Equal(ApprovalChoice.Reject, decision.Choice);
    }

    [Fact]
    public async Task The_end_of_the_input_rejects()
    {
        var (decision, _) = await Ask(typed: string.Empty);

        Assert.Equal(ApprovalChoice.Reject, decision.Choice);
    }

    [Fact]
    public async Task The_comment_is_kept_and_an_empty_one_is_not()
    {
        var (withComment, _) = await Ask("a\n  fault looked real  \n");
        var (without, _) = await Ask("a\n\n");

        Assert.Equal("fault looked real", withComment.Comment);
        Assert.Null(without.Comment);
    }

    [Fact]
    public async Task Shows_what_will_run_what_it_risks_why_what_is_rechecked_and_how_long_is_left()
    {
        var (_, shown) = await Ask("r\n\n");

        Assert.Contains("expires in 9 min 41 s", shown, StringComparison.Ordinal);
        Assert.Contains("RestartService on catalog-api", shown, StringComparison.Ordinal);
        Assert.Contains("The service is unavailable while it restarts.", shown, StringComparison.Ordinal);
        Assert.Contains("A restart returns catalog-api to a clean state.", shown, StringComparison.Ordinal);
        Assert.Contains("error-rate-above-5pct on catalog-api was 'true'", shown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Says_so_when_the_proposal_has_already_expired()
    {
        var (_, shown) = await Ask("a\n\n", now: Proposal.ExpiresAt + TimeSpan.FromSeconds(1));

        Assert.Contains("already expired", shown, StringComparison.Ordinal);
    }
}
