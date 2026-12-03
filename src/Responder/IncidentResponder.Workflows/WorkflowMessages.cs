using System.ComponentModel;
using System.Text.Json.Serialization;
using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

// The messages that travel along the edges. Each executor declares one of these as input and one as output, so the
// compiler checks the wiring (compare with an AIAgent on an edge: ChatMessage in, List<ChatMessage> out).
// Plain records on purpose: Phase 3 checkpoints serialize every message that is in flight.

/// <summary>
/// What kind of check confirms or rules out a hypothesis. A fixed set on purpose: each kind will be one investigator in
/// the fan-out, and the graph's edges are fixed before the run. Names, not numbers, in JSON: the schema the model
/// receives lists the names (see <see cref="Hypothesis.Kind"/> for why the explanation lives on the property).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<InvestigatorKind>))]
public enum InvestigatorKind
{
    /// <summary>Errors or exceptions in the service's own logs and traces: its code or its data.</summary>
    Application,

    /// <summary>A service it calls is failing or slow. The check reads the callee's logs, not only the caller's.</summary>
    Dependencies,

    /// <summary>Database connections: pool exhausted, database down or slow.</summary>
    Database,

    /// <summary>A deployment or configuration change right before the symptoms started.</summary>
    Deployment,

    /// <summary>CPU, memory, threads or queues exhausted.</summary>
    Resources,
}

/// <summary>One thing worth investigating. Produced by the triage model, then cleaned by <see cref="TriageValidator"/>.</summary>
/// <param name="Kind">
/// What to check. Repeated in words here on purpose: enum value descriptions never reach the model, this does
/// (same lesson as <see cref="Diagnosis.Category"/>).
/// </param>
/// <param name="Service">The service the hypothesis is about.</param>
/// <param name="Statement">What might be wrong, in one sentence.</param>
public sealed record Hypothesis(
    [property: Description(
        "What kind of check would confirm or rule this out. " +
        "Application: errors or exceptions in the service's own logs and traces (its code or data). " +
        "Dependencies: a service it calls is failing or slow; the check reads that callee's logs. " +
        "Database: database connections exhausted, database down or slow. " +
        "Deployment: a deployment or configuration change just before the symptoms. " +
        "Resources: CPU, memory, threads or queues exhausted.")]
    InvestigatorKind Kind,
    [property: Description("The service this hypothesis is about: exactly one of the service names listed in the instructions")]
    string Service,
    [property: Description("What might be wrong and why the alert suggests it, in one sentence. A suspicion, not a conclusion")]
    string Statement);

/// <summary>What the triage model answers: a list is not a valid root for a JSON schema, so it sits inside an object.</summary>
public sealed record TriageProposal(IReadOnlyList<Hypothesis> Hypotheses);

/// <summary>What the triage step hands to the investigation: the alert and what to look into.</summary>
/// <param name="Alert">The alert that opened the incident, carried along so later steps do not need to look it up.</param>
/// <param name="Hypotheses">Cleaned by <see cref="TriageValidator"/>: known services only, no duplicates, at most five.</param>
public sealed record Triage(Alert Alert, IReadOnlyList<Hypothesis> Hypotheses);

/// <summary>
/// What an investigator model concludes. There is no "skipped" here on purpose: only code can know that nothing was
/// checked (see <see cref="FindingStatus"/>), the model must always have looked.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<Verdict>))]
public enum Verdict
{
    Confirmed,
    RuledOut,
    Inconclusive,
}

/// <summary>The structured answer of an investigator model.</summary>
public sealed record InvestigatorReport(
    [property: Description(
        "Confirmed: the telemetry you read supports the hypothesis. " +
        "RuledOut: you checked and it does not hold. " +
        "Inconclusive: the telemetry is not enough to say; state what is missing in the summary.")]
    Verdict Verdict,
    [property: Description("What you found, in one to three sentences. Quote the exact error message when there is one")]
    string Summary,
    [property: Description("Only what you read in tool results. Source like 'logs:catalog-api' or 'trace:<id>'")]
    IReadOnlyList<Evidence> Evidence);

/// <summary>
/// How an investigation ended. "Never checked" and "checked and clean" must stay apart: the aggregator must not read a
/// step that did not run as a step that found nothing.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<FindingStatus>))]
public enum FindingStatus
{
    /// <summary>No hypothesis of this kind: nobody looked, and nothing is implied about the system.</summary>
    Skipped,

    /// <summary>Looked, and the telemetry supports the hypothesis.</summary>
    Confirmed,

    /// <summary>Looked, and the hypothesis does not hold.</summary>
    RuledOut,

    /// <summary>Looked, but could not tell: not enough telemetry, a timeout, or the investigation failed.</summary>
    Inconclusive,
}

/// <summary>
/// What one investigator hands to the aggregator. Every investigator always sends exactly one, even when it has nothing
/// to check: a fan-in barrier whose source stays silent delivers nothing at all (see FanInBarrierTests).
/// </summary>
/// <param name="Alert">Carried along, like in every message: the aggregator can only see what arrives on its edge.</param>
public sealed record Finding(
    Alert Alert,
    InvestigatorKind Kind,
    FindingStatus Status,
    string Summary,
    IReadOnlyList<Evidence> Evidence,
    long InputTokens,
    long OutputTokens);

/// <summary>
/// What waits in the workflow's shared state while a human decides. The approval port's answer carries only the decision,
/// so the gate reads the diagnosis and the proposal back from here.
/// </summary>
public sealed record PendingRemediation(Diagnosis Diagnosis, RemediationProposal Proposal);

/// <summary>What the gate hands to the executor: a proposal that is approved, fresh and whose preconditions still hold.</summary>
/// <param name="Proposal">As it will run: if a human modified it, this is the modified one.</param>
/// <param name="GateDetail">What the gate said, for the incident record.</param>
public sealed record ClearedRemediation(Diagnosis Diagnosis, RemediationProposal Proposal, string GateDetail);

/// <summary>
/// What the remediation model suggests, before code has a say. No preconditions and no expiry here on purpose: the model
/// never writes what must still hold at execution time, code does (see <see cref="RemediationValidator"/>).
/// </summary>
public sealed record RemediationSuggestion(
    [property: Description(
        "The one action you recommend, or null when none of the allowed actions fits the diagnosis. " +
        "ClearFault: remove an active fault from the service. RestartService: restart the service. " +
        "Prefer null over a guess: a wrong action on a running service does harm.")]
    RemediationAction? Action,
    [property: Description("The service the action runs against: the service where the root cause is")]
    string Target,
    [property: Description("What could go wrong if the action is run, in one sentence")]
    string Risk,
    [property: Description("Why this action fixes the diagnosed cause, in one or two sentences, citing the evidence")]
    string Rationale);
