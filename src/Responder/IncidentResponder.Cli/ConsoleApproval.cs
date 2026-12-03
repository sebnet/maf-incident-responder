using IncidentResponder.Core;

namespace IncidentResponder.Cli;

/// <summary>
/// Shows a remediation proposal to the person at the terminal and turns their answer into an <see cref="ApprovalDecision"/>.
/// Reads and writes through a reader and a writer, so it can be tested without a console. Only an explicit "a" or "approve"
/// approves: an empty line, a typo or the end of the input all reject. The answer decides nothing by itself: the gate still
/// rechecks the expiry and the preconditions before anything runs.
/// </summary>
public static class ConsoleApproval
{
    // TODO(F3): offer Modify here when more than one RemediationAction exists. With one action there is nothing to pick.
    public static async Task<ApprovalDecision> AskAsync(
        RemediationProposal proposal, TimeProvider time, TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var left = proposal.ExpiresAt - time.GetUtcNow();
        await output.WriteLineAsync();
        await output.WriteLineAsync(left > TimeSpan.Zero
            ? $"Proposed remediation (expires in {(int)left.TotalMinutes} min {left.Seconds} s)"
            : "Proposed remediation (already expired: approving it will not run it)");
        await output.WriteLineAsync($"  Action:    {proposal.Action} on {proposal.Target}");
        await output.WriteLineAsync($"  Risk:      {proposal.Risk}");
        await output.WriteLineAsync($"  Rationale: {proposal.Rationale}");
        await output.WriteLineAsync("  Checked again right before it runs:");
        foreach (var precondition in proposal.Preconditions)
        {
            await output.WriteLineAsync($"    {precondition.Signal} on {precondition.Target} was '{precondition.Expected}'");
        }

        await output.WriteAsync("Approve? [a]pprove / [r]eject (anything else rejects): ");
        var answer = (await input.ReadLineAsync(cancellationToken))?.Trim();
        var approved = string.Equals(answer, "a", StringComparison.OrdinalIgnoreCase) || string.Equals(answer, "approve", StringComparison.OrdinalIgnoreCase);

        await output.WriteAsync("Comment (optional, Enter to skip): ");
        var comment = (await input.ReadLineAsync(cancellationToken))?.Trim();

        return new ApprovalDecision(approved ? ApprovalChoice.Approve : ApprovalChoice.Reject, Comment: string.IsNullOrEmpty(comment) ? null : comment);
    }
}
