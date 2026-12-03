using System.Globalization;
using IncidentResponder.Core;

namespace IncidentResponder.Telemetry;

/// <summary>
/// Where the lab's AppHost is and which services may be restarted.
/// </summary>
/// <param name="AppHostPath">The AppHost project (or its folder). Passed to every command so the right AppHost is targeted.</param>
/// <param name="Services">
/// The only targets the executor accepts. Given by the composition root (the service map), not typed by a model or a
/// human: a name that is not in this list never reaches a command line.
/// </param>
/// <param name="AspireCommand">The Aspire CLI. Looked up on the PATH when it is just a name.</param>
/// <param name="RestartTimeout">How long the restart command may take. A restart of a lab service took about 7 s.</param>
/// <param name="HealthyTimeout">How long to wait for the service to report healthy again after the restart.</param>
public sealed record AspireRemediationOptions(
    string AppHostPath,
    IReadOnlyCollection<string> Services,
    string AspireCommand = "aspire",
    TimeSpan RestartTimeout = default,
    TimeSpan HealthyTimeout = default)
{
    public TimeSpan EffectiveRestartTimeout => RestartTimeout == default ? TimeSpan.FromSeconds(60) : RestartTimeout;

    public TimeSpan EffectiveHealthyTimeout => HealthyTimeout == default ? TimeSpan.FromSeconds(60) : HealthyTimeout;
}

/// <summary>
/// Restarts a lab service through the Aspire CLI (<c>aspire resource &lt;service&gt; restart</c>), then waits until it is
/// healthy again. Lab only. This is the one thing in the responder that changes a system, so it is reached only through the
/// gate. In the lab a restart also resets the injected state (it lives in process memory), which is why a restart, and not
/// a call to the lab's control endpoint, is the remediation (AGENTS.md section 6.5).
/// </summary>
public sealed class AspireRemediationExecutor(AspireRemediationOptions options, ICommandRunner runner, TimeProvider time) : IRemediationExecutor
{
    public async Task<string> ExecuteAsync(RemediationAction action, string target, CancellationToken cancellationToken = default)
    {
        if (action != RemediationAction.RestartService)
        {
            throw new NotSupportedException($"'{action}' is not an action this executor can run.");
        }

        // Exact, case-insensitive match against the allowed list; the canonical spelling is what reaches the command line.
        var service = options.Services.FirstOrDefault(s => string.Equals(s, target?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"'{target}' is not a service that can be restarted.", nameof(target));

        var started = time.GetTimestamp();

        var restart = await runner.RunAsync(
            options.AspireCommand,
            ["resource", service, "restart", "--non-interactive", "--apphost", options.AppHostPath],
            options.EffectiveRestartTimeout,
            cancellationToken);
        if (restart.ExitCode != 0)
        {
            throw new InvalidOperationException($"Restarting {service} failed (exit code {restart.ExitCode}): {Tail(restart.Output)}");
        }

        var healthy = await runner.RunAsync(
            options.AspireCommand,
            ["wait", service, "--timeout", ((int)options.EffectiveHealthyTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture), "--non-interactive", "--apphost", options.AppHostPath],
            options.EffectiveHealthyTimeout + TimeSpan.FromSeconds(15), // the CLI enforces its own timeout; this one only catches a hung process
            cancellationToken);
        if (healthy.ExitCode != 0)
        {
            throw new InvalidOperationException($"{service} was restarted but did not become healthy (exit code {healthy.ExitCode}): {Tail(healthy.Output)}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"Restarted {service}; it reported healthy again after {time.GetElapsedTime(started).TotalSeconds:N1} s.");
    }

    /// <summary>The last lines of a command's output, as plain text: what a person needs to see why it failed.</summary>
    private static string Tail(string output)
    {
        var lines = TerminalText.Plain(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? "no output" : string.Join(" | ", lines.TakeLast(3));
    }
}
