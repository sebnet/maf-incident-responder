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

/// <summary>What the investigation found. Carries the run's token usage so the cost of a step is visible downstream.</summary>
public sealed record Investigation(Alert Alert, Diagnosis Diagnosis, long InputTokens, long OutputTokens);
