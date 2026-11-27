using System.Text.Json;
using IncidentResponder.Agents;
using IncidentResponder.Core;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Evals;

/// <summary>A tool call the model made: the tool's name and its arguments as text.</summary>
public sealed record ToolCallInfo(string Name, IReadOnlyDictionary<string, string> Arguments)
{
    public static IReadOnlyList<ToolCallInfo> From(AgentResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return FromMessages(response.Messages);
    }

    public static IReadOnlyList<ToolCallInfo> FromMessages(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return
        [
            .. messages
                .SelectMany(m => m.Contents)
                .OfType<FunctionCallContent>()
                .Select(c => new ToolCallInfo(
                    c.Name,
                    (c.Arguments ?? new Dictionary<string, object?>()).ToDictionary(a => a.Key, a => AsText(a.Value), StringComparer.OrdinalIgnoreCase))),
        ];
    }

    // Arguments arrive as plain values from the in-process tools, but as JsonElement when they come from a model response.
    private static string AsText(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? string.Empty,
        _ => value.ToString() ?? string.Empty,
    };
}

/// <summary>
/// Does every piece of evidence the diagnosis cites correspond to something the agent actually did? A source is the
/// model's own label ("logs:catalog-api"), so it can name a tool call that never happened: true fact, invented source.
/// Deterministic: it compares the label with the recorded tool calls, no model involved.
/// </summary>
public static class EvidenceCheck
{
    private const int MinTraceIdPrefix = 8;

    /// <summary>
    /// The cited sources with no matching tool call. Recognised forms, with what must have happened:
    /// <c>logs:&lt;service&gt;</c> → get_error_logs for that service; <c>metric:&lt;service&gt; …</c> (or <c>metrics:</c>) →
    /// get_metric for it; <c>trace:&lt;id&gt;</c> → get_trace for that id (a prefix of at least 8 characters is accepted);
    /// <c>runbook:&lt;name&gt;</c> → that runbook exists (<paramref name="runbookNames"/> is empty when RAG is off, so any
    /// runbook citation then fails). Any other form is reported too: this agent has no other source of evidence.
    /// </summary>
    /// <param name="incidentIds">
    /// Ids of the past incidents the memory search returned during the run: <c>incident:&lt;id&gt;</c> is supported when the
    /// id is one of them. Null or empty when memory is off, so any incident citation then fails.
    /// </param>
    public static IReadOnlyList<string> Unsupported(
        Diagnosis diagnosis, IReadOnlyList<ToolCallInfo> calls, IReadOnlyCollection<string> runbookNames,
        IReadOnlyCollection<string>? incidentIds = null)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(runbookNames);

        return [.. diagnosis.Evidence.Select(e => e.Source).Where(source => !IsSupported(source, calls, runbookNames, incidentIds ?? []))];
    }

    private static bool IsSupported(
        string source, IReadOnlyList<ToolCallInfo> calls, IReadOnlyCollection<string> runbookNames, IReadOnlyCollection<string> incidentIds)
    {
        var colon = source.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return false;
        }

        var kind = source[..colon].Trim().ToLowerInvariant();
        var target = source[(colon + 1)..].Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (target.Length == 0)
        {
            return false;
        }

        return kind switch
        {
            "logs" => calls.Any(c => IsCall(c, TelemetryTools.GetErrorLogsName, "service", target)),
            "metric" or "metrics" => calls.Any(c => IsCall(c, TelemetryTools.GetMetricName, "service", target)),
            "trace" => calls.Any(c => c.Name == TelemetryTools.GetTraceName && c.Arguments.TryGetValue("traceId", out var id)
                && (string.Equals(id, target, StringComparison.OrdinalIgnoreCase)
                    || (target.Length >= MinTraceIdPrefix && id.StartsWith(target, StringComparison.OrdinalIgnoreCase)))),
            // A model often writes the file name ("...-exhausted.md") although the retrieved context says "SourceDocName: ...-exhausted":
            // the same runbook, so the extension is not held against it.
            "runbook" => runbookNames.Contains(
                target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? target[..^3] : target, StringComparer.OrdinalIgnoreCase),
            // Only an incident the search actually returned in this run: citing one by a remembered id is an invented source.
            "incident" => incidentIds.Contains(target, StringComparer.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static bool IsCall(ToolCallInfo call, string tool, string argument, string expected) =>
        call.Name == tool && call.Arguments.TryGetValue(argument, out var actual)
        && string.Equals(actual.Trim(), expected, StringComparison.OrdinalIgnoreCase);
}
