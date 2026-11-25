using System.Text;

namespace IncidentResponder.Agents;

/// <summary>
/// Splits a runbook into one chunk per "##" section. Deterministic code: no model involved.
/// Runbooks are short and every section answers one question (what do I see, how do I confirm, what do I do),
/// so a section is a natural unit to retrieve. Fixed-size chunking would cut sections in the middle.
/// </summary>
public static class RunbookParser
{
    private const string PreambleSection = "Overview";

    public static IReadOnlyList<RunbookChunk> Split(string runbookName, string markdown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runbookName);
        ArgumentNullException.ThrowIfNull(markdown);

        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var title = lines.FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal)) ?? $"# {runbookName}";

        var chunks = new List<RunbookChunk>();
        var section = PreambleSection;
        var body = new StringBuilder();
        var inFence = false;
        var sawTitle = false;

        void Flush()
        {
            var text = body.ToString().Trim();
            if (text.Length > 0)
            {
                chunks.Add(new RunbookChunk
                {
                    Key = $"{runbookName}#{chunks.Count}",
                    RunbookName = runbookName,
                    Section = section,
                    Text = $"{title}\n## {section}\n{text}",
                });
            }

            body.Clear();
        }

        foreach (var line in lines)
        {
            // A "##" inside a code block (a shell comment, say) is not a heading.
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }

            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                section = line[3..].Trim();
                continue;
            }

            // The title line is repeated in every chunk, so it is not part of the preamble body.
            if (!sawTitle && line.StartsWith("# ", StringComparison.Ordinal))
            {
                sawTitle = true;
                continue;
            }

            body.AppendLine(line);
        }

        Flush();
        return chunks;
    }
}
