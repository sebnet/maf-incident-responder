using IncidentResponder.Telemetry;

namespace IncidentResponder.Tests.Fakes;

/// <summary>Records every command it is asked to run and answers from a script. Nothing is ever started.</summary>
public sealed class FakeCommandRunner : ICommandRunner
{
    private readonly Queue<CommandResult> _results = new();

    public List<(string FileName, IReadOnlyList<string> Arguments, TimeSpan Timeout)> Calls { get; } = [];

    public FakeCommandRunner Returns(int exitCode, string output = "")
    {
        _results.Enqueue(new CommandResult(exitCode, output));
        return this;
    }

    public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Calls.Add((fileName, arguments, timeout));
        return _results.Count > 0
            ? Task.FromResult(_results.Dequeue())
            : throw new InvalidOperationException("FakeCommandRunner: no scripted result left. The executor ran more commands than the test expected.");
    }
}
