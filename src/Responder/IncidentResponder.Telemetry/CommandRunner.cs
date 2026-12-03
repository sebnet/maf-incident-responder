using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace IncidentResponder.Telemetry;

/// <summary>What a finished command printed (stdout and stderr together, in arrival order) and how it ended.</summary>
public sealed record CommandResult(int ExitCode, string Output);

/// <summary>
/// Runs an external program. An interface so the code that decides what to run can be tested without running anything.
/// </summary>
public interface ICommandRunner
{
    /// <exception cref="TimeoutException">The command did not finish within <paramref name="timeout"/> and was killed.</exception>
    Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>
/// Starts the program directly, with no shell in between: arguments are passed as a list, so nothing in them is
/// interpreted (no quoting rules, no <c>&amp;&amp;</c>, no expansion).
/// </summary>
public sealed class ProcessCommandRunner : ICommandRunner
{
    public async Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var start = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        var output = new StringBuilder();
        void Collect(object _, DataReceivedEventArgs e)
        {
            if (e.Data is not null)
            {
                lock (output)
                {
                    output.AppendLine(e.Data);
                }
            }
        }

        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException($"'{fileName}' did not finish within {timeout.TotalSeconds:N0} s and was stopped.");
        }

        // The asynchronous readers may still hold the last lines: this overload waits until they are done.
        process.WaitForExit();

        lock (output)
        {
            return new CommandResult(process.ExitCode, output.ToString());
        }
    }
}

/// <summary>Removes the terminal colouring and hyperlinks that the Aspire CLI writes, so a message can be read as plain text.</summary>
internal static partial class TerminalText
{
    public static string Plain(string text) => Escapes().Replace(text, string.Empty).Trim();

    // CSI sequences (colours, cursor) and OSC sequences (hyperlinks), ended by BEL or ESC \.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)")]
    private static partial Regex Escapes();
}
