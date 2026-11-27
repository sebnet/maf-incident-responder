using IncidentResponder.Core;

namespace IncidentResponder.Evals;

/// <summary>
/// One line of evals/runs/*.jsonl: everything needed to compare this run with a later one (what ran, with which
/// model, prompt version and MAF version, and what came out).
/// </summary>
/// <param name="Commit">Git commit of the repo (prompts are code), with "+dirty" if there were uncommitted changes.</param>
/// <param name="Error">Why the run didn't produce a usable diagnosis (it is then scored as wrong, not skipped).</param>
/// <param name="NotBefore">Lower bound of every tool's look-back window in this run.</param>
/// <param name="TraceId">Trace of the diagnosis in Tempo (service incident-responder-evals); null when not exported.</param>
/// <param name="Retrieved">
/// Runbook sections the search handed to the agent during this run (null when RAG was off). Saved so that retrieval can
/// be judged apart from the answer, without digging the prompt out of Tempo.
/// </param>
/// <param name="RetrievedIncidents">
/// Ids of the past incidents the memory search returned during this run, in order, one entry per hit (null when memory was
/// off, empty when it was never searched or found nothing).
/// </param>
public sealed record RunRecord(
    DateTimeOffset StartedAt,
    string Phase,
    string ScenarioId,
    int Repetition,
    string Model,
    string Commit,
    string MafVersion,
    DateTimeOffset InjectedAt,
    DateTimeOffset NotBefore,
    double LatencySeconds,
    Diagnosis? Diagnosis,
    Score? Score,
    RunMetrics? Metrics,
    decimal? EstimatedCostUsd,
    string? Error,
    string? TraceId,
    IReadOnlyList<RetrievedSection>? Retrieved = null,
    IReadOnlyList<string>? RetrievedIncidents = null);

/// <summary>One runbook section that was put in front of the agent. The text is not kept: the runbook file has it.</summary>
public sealed record RetrievedSection(string Runbook, string Section, double? Score)
{
    /// <summary>"runbook / Section", the form used by <c>expected.relevantSections</c> in the scenario files.</summary>
    public string Key => $"{Runbook} / {Section}";
}
