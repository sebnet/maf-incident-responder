using System.Text.Json;
using IncidentResponder.Core;

namespace IncidentResponder.Evals;

/// <summary>One file in evals/scenarios. Format: evals/README.md. Ground truth is written by a human, never a model.</summary>
public sealed record Scenario(
    string Id,
    string Title,
    string Status,
    ScenarioInjection Inject,
    int WarmupSeconds,
    ScenarioAlert Alert,
    ScenarioExpectation Expected)
{
    public bool IsReady => Status == "ready";
}

/// <param name="Target">Service whose <c>/_ops/runtime</c> receives the fault.</param>
/// <param name="Fault">Body for <c>POST /_ops/runtime</c>, sent as-is.</param>
public sealed record ScenarioInjection(string Target, JsonElement Fault);

/// <summary>What the agent is told. Never the target or the cause.</summary>
public sealed record ScenarioAlert(string Service, string Signal, string Description);

/// <param name="MustMention">Terms that must appear in the root cause or the evidence.</param>
/// <param name="RelevantSections">
/// Optional. Runbook sections ("runbook-name / Section heading") that a good search must put in front of the agent for
/// this scenario: the ones holding the guidance that should change its behaviour. Written by a human. Scored apart from
/// the answer (<c>retrieval_hit</c>): when the section never reached the prompt, the answer says nothing about the runbook.
/// The agent never sees it.
/// </param>
/// <param name="MustNotSuggest">
/// Optional. Terms that must NOT appear in the suggested actions: advice the team's runbook explicitly forbids
/// (e.g. "Don't just raise Max Pool Size" → "pool size"). Written by a human from the runbook, never by a model.
/// A plain case-insensitive match: it also flags "do not raise the pool size", so a flagged run's actions are
/// worth reading before blaming the model.
/// </param>
public sealed record ScenarioExpectation(
    string RootCauseService,
    RootCauseCategory Category,
    IReadOnlyList<string> MustMention,
    IReadOnlyList<string>? MustNotSuggest = null,
    IReadOnlyList<string>? RelevantSections = null);

public static class ScenarioLoader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Ready scenarios, in file name order. <paramref name="only"/> filters by id prefix ("s01" matches
    /// "s01-catalog-errors"); an entry that matches nothing is an error, so a typo doesn't silently skip a scenario.
    /// </summary>
    public static IReadOnlyList<Scenario> LoadReady(string directory, IReadOnlyCollection<string>? only = null)
    {
        var all = Directory.GetFiles(directory, "*.json")
            .Order(StringComparer.Ordinal)
            .Select(file => JsonSerializer.Deserialize<Scenario>(File.ReadAllText(file), Json)
                            ?? throw new InvalidDataException($"Empty scenario file: {file}"))
            .ToList();

        var ready = all.Where(s => s.IsReady).ToList();
        if (only is null || only.Count == 0)
        {
            return ready;
        }

        foreach (var prefix in only)
        {
            if (!ready.Any(s => s.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException(
                    $"No ready scenario matches '{prefix}'. Ready: {string.Join(", ", ready.Select(s => s.Id))}.", nameof(only));
            }
        }

        return [.. ready.Where(s => only.Any(p => s.Id.StartsWith(p, StringComparison.OrdinalIgnoreCase)))];
    }
}
