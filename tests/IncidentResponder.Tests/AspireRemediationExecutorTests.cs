using IncidentResponder.Core;
using IncidentResponder.Telemetry;
using IncidentResponder.Tests.Fakes;

namespace IncidentResponder.Tests;

/// <summary>
/// The only code that changes the lab. What is checked here is what reaches the command line: exact arguments, a closed
/// list of targets, and failures that are reported as failures. No process is started (a fake runner records the commands).
/// </summary>
public sealed class AspireRemediationExecutorTests
{
    private const string AppHost = @"C:\repo\src\Lab\IncidentLab.AppHost\IncidentLab.AppHost.csproj";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AspireRemediationOptions Options = new(AppHost, ["catalog-api", "orders-api"]);

    private static AspireRemediationExecutor Create(FakeCommandRunner runner) => new(Options, runner, TimeProvider.System);

    [Fact]
    public async Task Restarts_the_service_with_the_cli_and_then_waits_for_it_to_be_healthy()
    {
        var runner = new FakeCommandRunner().Returns(0, "restarted").Returns(0, "healthy");

        var done = await Create(runner).ExecuteAsync(RemediationAction.RestartService, "catalog-api", Ct);

        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal("aspire", runner.Calls[0].FileName);
        Assert.Equal(["resource", "catalog-api", "restart", "--non-interactive", "--apphost", AppHost], runner.Calls[0].Arguments);
        Assert.Equal(["wait", "catalog-api", "--timeout", "60", "--non-interactive", "--apphost", AppHost], runner.Calls[1].Arguments);
        Assert.StartsWith("Restarted catalog-api; it reported healthy again after ", done, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_canonical_service_name_reaches_the_command_line_whatever_the_casing()
    {
        var runner = new FakeCommandRunner().Returns(0).Returns(0);

        await Create(runner).ExecuteAsync(RemediationAction.RestartService, "  Catalog-API ", Ct);

        Assert.Equal("catalog-api", runner.Calls[0].Arguments[1]);
    }

    [Theory]
    [InlineData("payments-api")]
    [InlineData("loadgen")]
    [InlineData("catalog-api; rm -rf /")]
    [InlineData("catalog-api --apphost elsewhere")]
    [InlineData("")]
    public async Task A_target_outside_the_allowed_list_never_reaches_a_command_line(string target)
    {
        var runner = new FakeCommandRunner();

        await Assert.ThrowsAsync<ArgumentException>(() => Create(runner).ExecuteAsync(RemediationAction.RestartService, target, Ct));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task An_action_it_does_not_know_runs_nothing()
    {
        var runner = new FakeCommandRunner();

        await Assert.ThrowsAsync<NotSupportedException>(() => Create(runner).ExecuteAsync((RemediationAction)99, "catalog-api", Ct));

        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task A_restart_that_fails_is_an_error_with_the_reason_and_the_wait_never_runs()
    {
        var runner = new FakeCommandRunner().Returns(1, "\u001b[31mResource 'catalog-api' not found.\u001b[0m\n");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(runner).ExecuteAsync(RemediationAction.RestartService, "catalog-api", Ct));

        Assert.Contains("exit code 1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Resource 'catalog-api' not found.", ex.Message, StringComparison.Ordinal); // colour codes are stripped
        Assert.DoesNotContain("\u001b", ex.Message, StringComparison.Ordinal);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task A_service_that_restarts_but_never_gets_healthy_is_reported_as_such()
    {
        var runner = new FakeCommandRunner().Returns(0).Returns(1, "Timed out waiting for resource 'catalog-api'.");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Create(runner).ExecuteAsync(RemediationAction.RestartService, "catalog-api", Ct));

        Assert.Contains("restarted but did not become healthy", ex.Message, StringComparison.Ordinal);
    }

    // ---- the real process runner: the parts that do not depend on the Aspire CLI ----

    [Fact]
    public async Task The_process_runner_returns_the_output_and_exit_code_of_a_real_program()
    {
        var result = await new ProcessCommandRunner().RunAsync("dotnet", ["--version"], TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"^\d+\.\d+\.\d+", result.Output.Trim());
    }

    [Fact]
    public async Task The_process_runner_reports_a_non_zero_exit_code_instead_of_throwing()
    {
        var result = await new ProcessCommandRunner().RunAsync("dotnet", ["this-command-does-not-exist"], TimeSpan.FromSeconds(30), Ct);

        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task The_process_runner_passes_arguments_without_a_shell_so_nothing_in_them_is_interpreted()
    {
        // With a shell, "&& echo injected" would run a second command and print a line that is exactly "injected".
        // Here they are only more arguments for dotnet, which may complain about them but never runs them.
        var result = await new ProcessCommandRunner().RunAsync("dotnet", ["--version", "&&", "echo", "injected"], TimeSpan.FromSeconds(30), Ct);

        var lines = result.Output.Split('\n', StringSplitOptions.TrimEntries);
        Assert.DoesNotContain("injected", lines);
    }
}
