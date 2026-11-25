using System.Text.Json;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using IncidentResponder.Evals;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Tests;

/// <summary>Does the evidence a diagnosis cites correspond to tool calls that really happened?</summary>
public sealed class EvidenceCheckTests
{
    private const string TraceId = "f7c9cd1a60e0ffb12361c2c27b8e95c1";

    private static ToolCallInfo Call(string tool, params (string Name, string Value)[] args) =>
        new(tool, args.ToDictionary(a => a.Name, a => a.Value, StringComparer.OrdinalIgnoreCase));

    private static readonly IReadOnlyList<ToolCallInfo> Calls =
    [
        Call(TelemetryTools.GetErrorLogsName, ("service", "orders-api"), ("minutes", "60")),
        Call(TelemetryTools.GetMetricName, ("service", "orders-api"), ("metric", "error_rate")),
        Call(TelemetryTools.GetTraceName, ("traceId", TraceId)),
    ];

    private static Diagnosis Citing(params string[] sources) =>
        new("catalog-api", RootCauseCategory.ApplicationError, "cause", 0.9, [.. sources.Select(s => new Evidence(s, "summary"))], ["act"]);

    private static readonly string[] Runbooks = ["orders-api-5xx-from-catalog-api"];

    [Fact]
    public void Sources_that_match_a_real_tool_call_are_supported()
    {
        var unsupported = EvidenceCheck.Unsupported(
            Citing("logs:orders-api", "metrics:orders-api error_rate", "metric:orders-api", $"trace:{TraceId}", "runbook:orders-api-5xx-from-catalog-api"),
            Calls, Runbooks);

        Assert.Empty(unsupported);
    }

    [Fact]
    public void A_source_for_a_service_whose_logs_were_never_queried_is_unsupported()
    {
        // The case from the Phase 1 notes: the fact may be true (it came from a trace), but the label is invented.
        var unsupported = EvidenceCheck.Unsupported(Citing("logs:orders-api", "logs:catalog-api"), Calls, Runbooks);

        Assert.Equal(["logs:catalog-api"], unsupported);
    }

    [Fact]
    public void A_trace_is_matched_by_its_id_and_by_a_prefix_of_at_least_eight_characters_but_not_a_short_one_or_another_trace()
    {
        Assert.Empty(EvidenceCheck.Unsupported(Citing($"trace:{TraceId[..8]}"), Calls, Runbooks));
        Assert.Equal(["trace:f7c9"], EvidenceCheck.Unsupported(Citing("trace:f7c9"), Calls, Runbooks));
        Assert.Equal(["trace:0000000000000000"], EvidenceCheck.Unsupported(Citing("trace:0000000000000000"), Calls, Runbooks));
    }

    [Fact]
    public void A_runbook_citation_needs_an_existing_runbook_and_never_passes_when_rag_is_off()
    {
        Assert.Equal(["runbook:made-up"], EvidenceCheck.Unsupported(Citing("runbook:made-up"), Calls, Runbooks));
        Assert.Equal(["runbook:orders-api-5xx-from-catalog-api"], EvidenceCheck.Unsupported(Citing("runbook:orders-api-5xx-from-catalog-api"), Calls, []));
    }

    [Fact]
    public void A_runbook_citation_with_the_md_extension_is_the_same_runbook()
    {
        // Seen in the Phase 2 eval: the model cited "runbook:orders-api-postgres-pool-exhausted.md", a real runbook.
        Assert.Empty(EvidenceCheck.Unsupported(Citing("runbook:orders-api-5xx-from-catalog-api.md"), Calls, Runbooks));
        Assert.Equal(["runbook:made-up.md"], EvidenceCheck.Unsupported(Citing("runbook:made-up.md"), Calls, Runbooks));
    }

    [Fact]
    public void A_metric_source_needs_a_metric_call_not_just_any_call_for_that_service()
    {
        var onlyLogs = new[] { Call(TelemetryTools.GetErrorLogsName, ("service", "orders-api")) };

        Assert.Equal(["metrics:orders-api error_rate"], EvidenceCheck.Unsupported(Citing("metrics:orders-api error_rate"), onlyLogs, Runbooks));
    }

    [Theory]
    [InlineData("alert:orders-api error rate")]
    [InlineData("orders-api logs")]
    [InlineData("logs:")]
    public void Unknown_or_malformed_source_forms_are_unsupported(string source)
    {
        Assert.Equal([source], EvidenceCheck.Unsupported(Citing(source), Calls, Runbooks));
    }

    [Fact]
    public void The_score_skips_the_evidence_check_without_tool_calls_and_applies_it_with_them()
    {
        var expected = new ScenarioExpectation("catalog-api", RootCauseCategory.ApplicationError, ["catalog-api"]);
        var diagnosis = Citing("logs:catalog-api"); // catalog-api logs were never queried in Calls

        Assert.True(Scorer.Score(expected, diagnosis).EvidenceOk);                          // not checked
        var checkedScore = Scorer.Score(expected, diagnosis, Calls, Runbooks);
        Assert.False(checkedScore.EvidenceOk);
        Assert.Equal(["logs:catalog-api"], checkedScore.UnsupportedEvidence);
        Assert.True(checkedScore.AllCorrect); // the diagnosis itself is still right: evidence is scored apart
    }

    [Fact]
    public void Tool_calls_are_read_from_the_messages_including_json_arguments_from_a_real_model()
    {
        // From a model response the arguments are JsonElement values; in-process tests use plain values.
        var messages = new[]
        {
            new ChatMessage(ChatRole.Assistant,
            [
                new FunctionCallContent("1", TelemetryTools.GetErrorLogsName,
                    new Dictionary<string, object?> { ["service"] = JsonSerializer.SerializeToElement("catalog-api"), ["minutes"] = JsonSerializer.SerializeToElement(60) }),
                new FunctionCallContent("2", TelemetryTools.GetTraceName, new Dictionary<string, object?> { ["traceId"] = TraceId }),
            ]),
            new ChatMessage(ChatRole.Assistant, "answer"),
        };

        var calls = ToolCallInfo.FromMessages(messages);

        Assert.Equal([TelemetryTools.GetErrorLogsName, TelemetryTools.GetTraceName], calls.Select(c => c.Name));
        Assert.Equal("catalog-api", calls[0].Arguments["service"]);
        Assert.Equal("60", calls[0].Arguments["minutes"]);
        Assert.Empty(EvidenceCheck.Unsupported(Citing("logs:catalog-api", $"trace:{TraceId}"), calls, []));
    }
}
