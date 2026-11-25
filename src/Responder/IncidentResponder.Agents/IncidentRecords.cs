using System.Globalization;
using System.Text.Json;
using IncidentResponder.Core;
using Microsoft.Extensions.AI;

namespace IncidentResponder.Agents;

/// <summary>Builds an <see cref="IncidentRecord"/> from a finished diagnosis. Deterministic: no model involved.</summary>
public static class IncidentRecords
{
    /// <summary>Longest result kept per tool call. The tools already return summaries, so this is a safety limit.</summary>
    public const int MaxSignalChars = 600;

    /// <param name="diagnosis">The diagnosis a person is confirming.</param>
    /// <param name="messages">The run's messages: the tool calls and their results become <see cref="IncidentRecord.Signals"/>.</param>
    /// <param name="fix">What actually fixed it, in the confirming person's words (null or blank when not known).</param>
    public static IncidentRecord From(Diagnosis diagnosis, IEnumerable<ChatMessage> messages, string? fix, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(time);

        var now = time.GetUtcNow();
        var contents = messages.SelectMany(m => m.Contents).ToList();
        var results = contents.OfType<FunctionResultContent>().GroupBy(r => r.CallId).ToDictionary(g => g.Key, g => g.First());

        var signals = contents.OfType<FunctionCallContent>()
            .Select(call =>
            {
                var args = string.Join(", ", (call.Arguments ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}={AsText(a.Value)}"));
                var result = results.TryGetValue(call.CallId, out var r) ? Shorten(AsText(r.Result)) : "(no result)";
                return $"{call.Name}({args}): {result}";
            })
            .ToList();

        return new IncidentRecord(
            string.Create(CultureInfo.InvariantCulture, $"inc-{now:yyyyMMdd-HHmm}-{Guid.NewGuid().ToString("N")[..4]}"),
            now,
            diagnosis.RootCauseService,
            diagnosis.Category,
            diagnosis.RootCause,
            string.IsNullOrWhiteSpace(fix) ? null : fix.Trim(),
            [.. diagnosis.Evidence.Select(e => $"{e.Source}: {e.Summary}")],
            signals);
    }

    // Tool results arrive as JsonElement (indented): re-serializing writes it compact, which is what the model read as well.
    private static string AsText(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        JsonElement e => JsonSerializer.Serialize(e),
        _ => value.ToString() ?? string.Empty,
    };

    private static string Shorten(string text) => text.Length <= MaxSignalChars ? text : text[..MaxSignalChars] + "...";
}
