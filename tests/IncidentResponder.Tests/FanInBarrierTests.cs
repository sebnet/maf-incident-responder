using Microsoft.Agents.AI.Workflows;

namespace IncidentResponder.Tests;

/// <summary>
/// What the framework does at a fan-in barrier, measured (MAF 1.28.0) because the Phase 3 fan-out depends on it.
/// These tests pin the framework's behaviour, not ours: if one fails after a MAF upgrade, the investigators' "always
/// answer" rule (a skipped one answers "skipped") may no longer be needed, or something else changed. Read the diff
/// of the release notes before relaxing it.
/// </summary>
public sealed class FanInBarrierTests
{
    [SendsMessage(typeof(string))]
    private sealed class Start() : Executor<string>("start")
    {
        public override async ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
            await context.SendMessageAsync(message, cancellationToken: cancellationToken);
    }

    // Answers with its id, or says nothing at all.
    [SendsMessage(typeof(string))]
    private sealed class Branch(string id, bool answers) : Executor<string>(id)
    {
        public override async ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        {
            if (answers)
            {
                await context.SendMessageAsync($"result-from-{this.Id}", cancellationToken: cancellationToken);
            }
        }
    }

    // Called once per incoming message; OnMessageDeliveryFinishedAsync fires after the last one (Concurrent sample).
    // The declared type is matched against the exact runtime type of what is yielded: a collection expression or an
    // interface type here would be refused ("Cannot output object of type <>z__ReadOnlyArray").
    [YieldsOutput(typeof(string[]))]
    private sealed class Aggregate() : Executor<string>("aggregate")
    {
        private readonly List<string> _received = [];

        public override ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        {
            _received.Add(message);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnMessageDeliveryFinishedAsync(IWorkflowContext context, CancellationToken cancellationToken = default) =>
            context.YieldOutputAsync(_received.ToArray(), cancellationToken);
    }

    // Like Aggregate, but it SENDS from the finished-hook instead of yielding: the Phase 3 remediation tail hangs off it.
    [SendsMessage(typeof(string))]
    private sealed class SendingAggregate() : Executor<string>("aggregate")
    {
        private readonly List<string> _received = [];

        public override ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        {
            _received.Add(message);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnMessageDeliveryFinishedAsync(IWorkflowContext context, CancellationToken cancellationToken = default) =>
            context.SendMessageAsync(string.Join("+", _received.Order()), cancellationToken: cancellationToken);
    }

    [YieldsOutput(typeof(string))]
    private sealed class Sink() : Executor<string>("sink")
    {
        public override ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default) =>
            context.YieldOutputAsync($"sink-got:{message}", cancellationToken);
    }

    private static async Task<(IReadOnlyList<string>? Output, string? Failure)> RunAsync(bool secondBranchAnswers)
    {
        var start = new Start();
        var aggregate = new Aggregate();
        Executor[] branches = [new Branch("a", true), new Branch("b", secondBranchAnswers), new Branch("c", true)];
        var workflow = new WorkflowBuilder(start)
            .AddFanOutEdge(start, branches.Select(b => (ExecutorBinding)b))
            .AddFanInBarrierEdge(branches.Select(b => (ExecutorBinding)b), aggregate)
            .WithOutputFrom(aggregate)
            .Build();

        IReadOnlyList<string>? output = null;
        string? failure = null;
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, "go", cancellationToken: TestContext.Current.CancellationToken);
        await foreach (var evt in run.WatchStreamAsync(TestContext.Current.CancellationToken))
        {
            output = evt is WorkflowOutputEvent o && o.Is<string[]>(out var list) ? list : output;
            failure ??= evt switch
            {
                ExecutorFailedEvent f => $"{f.ExecutorId}: {(f.Data as Exception)?.Message ?? f.Data?.ToString()}",
                WorkflowErrorEvent e => $"workflow error: {e.Exception?.Message}",
                _ => null,
            };
        }

        return (output, failure);
    }

    [Fact]
    public async Task Delivers_every_message_once_when_all_branches_answer_in_no_guaranteed_order()
    {
        var (output, failure) = await RunAsync(secondBranchAnswers: true);

        Assert.Null(failure);
        // Compared as a set: the arrival order is arbitrary (it was c, b, a when measured). Aggregators must not depend on it.
        Assert.Equal(["result-from-a", "result-from-b", "result-from-c"], output!.Order());
    }

    [Fact]
    public async Task A_message_sent_from_the_finished_hook_reaches_the_next_node()
    {
        var start = new Start();
        var aggregate = new SendingAggregate();
        var sink = new Sink();
        Executor[] branches = [new Branch("a", true), new Branch("b", true)];
        var workflow = new WorkflowBuilder(start)
            .AddFanOutEdge(start, branches.Select(b => (ExecutorBinding)b))
            .AddFanInBarrierEdge(branches.Select(b => (ExecutorBinding)b), aggregate)
            .AddEdge(aggregate, sink)
            .WithOutputFrom(sink)
            .Build();

        string? output = null;
        string? failure = null;
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, "go", cancellationToken: TestContext.Current.CancellationToken);
        await foreach (var evt in run.WatchStreamAsync(TestContext.Current.CancellationToken))
        {
            output = evt is WorkflowOutputEvent o && o.Is<string>(out var text) ? text : output;
            failure ??= evt switch
            {
                ExecutorFailedEvent f => $"{f.ExecutorId}: {(f.Data as Exception)?.Message ?? f.Data?.ToString()}",
                WorkflowErrorEvent e => $"workflow error: {e.Exception?.Message}",
                _ => null,
            };
        }

        Assert.Null(failure);
        Assert.Equal("sink-got:result-from-a+result-from-b", output);
    }

    [Fact]
    public async Task A_silent_branch_makes_the_whole_barrier_deliver_nothing_without_any_error()
    {
        var (output, failure) = await RunAsync(secondBranchAnswers: false);

        // Not a hang and not an error: the run just ends. The answers of a and c are lost too.
        Assert.Null(failure);
        Assert.Null(output);
    }
}
