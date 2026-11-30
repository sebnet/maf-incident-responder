using IncidentResponder.Core;
using IncidentResponder.Tests.Fakes;
using IncidentResponder.Workflows;
using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Tests;

/// <summary>
/// The fan-in node: findings in (one per investigator, any order), one typed Diagnosis out, from a single model call.
/// A small feeder node stands in for the investigators and sends the findings the test wants.
/// </summary>
public sealed class AggregatorTests
{
    private static readonly Alert OrdersErrors = InvestigationWorkflowTests.OrdersErrors;

    private static readonly Finding Dependencies = new(
        OrdersErrors, InvestigatorKind.Dependencies, FindingStatus.Confirmed,
        "catalog-api logs 155 x InvalidOperationException: Cannot read item price.",
        [new Evidence("logs:catalog-api", "155 InvalidOperationException")], 1000, 100);

    private static readonly Finding Application = new(
        OrdersErrors, InvestigatorKind.Application, FindingStatus.Skipped, "No Application hypothesis: nothing was checked.", [], 0, 0);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [SendsMessage(typeof(Finding))]
    private sealed class Feeder(params Finding[] findings) : Executor<string>("feeder")
    {
        public override async ValueTask HandleAsync(string message, IWorkflowContext context, CancellationToken cancellationToken = default)
        {
            foreach (var finding in findings)
            {
                await context.SendMessageAsync(finding, cancellationToken: cancellationToken);
            }
        }
    }

    private static async Task<(Diagnosis? Diagnosis, string? Failure)> RunAsync(FakeChatClient chat, params Finding[] findings)
    {
        var feeder = new Feeder(findings);
        var aggregate = new AggregateExecutor(AggregatorAgent.Create(chat));
        var workflow = new WorkflowBuilder(feeder).AddEdge(feeder, aggregate).WithOutputFrom(aggregate).Build();

        Diagnosis? diagnosis = null;
        string? failure = null;
        await using var run = await InProcessExecution.RunStreamingAsync(workflow, "go", cancellationToken: Ct);
        await foreach (var evt in run.WatchStreamAsync(Ct))
        {
            diagnosis = evt is WorkflowOutputEvent o && o.Is<Diagnosis>(out var d) ? d : diagnosis;
            failure ??= evt switch
            {
                ExecutorFailedEvent f => $"executor:{f.ExecutorId}",
                WorkflowErrorEvent e => $"workflow:{e.Exception?.Message}",
                _ => null,
            };
        }

        return (diagnosis, failure);
    }

    [Fact]
    public async Task Collects_every_finding_and_asks_the_model_once_for_the_diagnosis()
    {
        var chat = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson);

        var (diagnosis, failure) = await RunAsync(chat, Application, Dependencies);

        Assert.Null(failure);
        Assert.Equal("catalog-api", diagnosis!.RootCauseService);
        var request = Assert.Single(chat.Requests); // one model call, however many findings
        var user = Assert.Single(request, m => m.Role == ChatRole.User).Text;
        Assert.Contains("Cannot read item price", user, StringComparison.Ordinal);
        Assert.Contains("logs:catalog-api", user, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lists_findings_in_a_fixed_order_whatever_order_they_arrived_in()
    {
        var first = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson);
        var second = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson);

        await RunAsync(first, Dependencies, Application);
        await RunAsync(second, Application, Dependencies);

        string UserText(FakeChatClient c) => Assert.Single(c.Requests[0], m => m.Role == ChatRole.User).Text;
        Assert.Equal(UserText(first), UserText(second)); // the same incident, the same prompt
        Assert.True(UserText(first).IndexOf("Application [", StringComparison.Ordinal) < UserText(first).IndexOf("Dependencies [", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Tells_the_model_which_findings_were_skipped_so_it_cannot_read_them_as_clean()
    {
        var chat = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson);

        await RunAsync(chat, Application, Dependencies);

        var user = Assert.Single(chat.Requests[0], m => m.Role == ChatRole.User).Text;
        Assert.Contains("Application [Skipped]", user, StringComparison.Ordinal);
        Assert.Contains("Dependencies [Confirmed]", user, StringComparison.Ordinal);
        Assert.Contains("Skipped: nobody looked", chat.Options[0]!.Instructions ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Has_no_tools_and_asks_for_the_Diagnosis_schema()
    {
        var chat = new FakeChatClient().EnqueueText(InvestigationWorkflowTests.DiagnosisJson);

        await RunAsync(chat, Dependencies);

        Assert.Empty(chat.Options[0]?.Tools ?? []);
        var schema = Assert.IsType<ChatResponseFormatJson>(chat.Options[0]?.ResponseFormat).Schema!.Value.GetRawText();
        Assert.Contains("rootCauseService", schema, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_model_fails_the_run_loudly_with_the_original_error()
    {
        var (diagnosis, failure) = await RunAsync(new FakeChatClient(), Dependencies); // nothing scripted: the model call throws

        Assert.Null(diagnosis);
        // The model call runs in OnMessageDeliveryFinishedAsync, not in a message handler: the framework reports that as a
        // WorkflowErrorEvent with the original exception, not as an ExecutorFailedEvent of the node.
        Assert.StartsWith("workflow:", failure, StringComparison.Ordinal);
        Assert.Contains("no scripted response", failure, StringComparison.Ordinal);
    }
}
