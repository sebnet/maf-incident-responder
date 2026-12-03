using System.ComponentModel;
using System.Text.Json.Serialization;

namespace IncidentResponder.Core;

/// <summary>An alert that opens an incident.</summary>
public sealed record Alert(string Service, string Signal, string Description, DateTimeOffset FiredAt);

/// <summary>A closed time range. Every telemetry query is bounded by one.</summary>
public sealed record TimeWindow(DateTimeOffset From, DateTimeOffset To)
{
    public static TimeWindow LastMinutes(TimeProvider time, int minutes)
    {
        ArgumentNullException.ThrowIfNull(time);
        var now = time.GetUtcNow();
        return new TimeWindow(now.AddMinutes(-minutes), now);
    }
}

/// <summary>A piece of evidence: where it came from and what it shows, in one or two sentences.</summary>
public sealed record Evidence(
    [property: Description("Where the evidence comes from, e.g. 'logs:orders-api' or 'trace:4bf92f...'")] string Source,
    [property: Description("What it shows, one or two sentences")] string Summary);

/// <summary>
/// What is wrong in the root-cause service (not what its callers experience).
/// The [Description]s on the values are for humans only: they don't reach the model's schema (see Diagnosis.Category).
/// The string converter matters: the JSON schema sent to the model lists the names, so deserialization must read names
/// too, whatever JsonSerializerOptions are used.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RootCauseCategory>))]
public enum RootCauseCategory
{
    [Description("The evidence is not enough to tell.")]
    Unknown,

    [Description("The service is running and reachable but fails requests because of its own code or data: exceptions, invalid data, bugs.")]
    ApplicationError,

    [Description("The service cannot reach something it depends on at all: it is down, refuses connections or times out at network level.")]
    DependencyFailure,

    [Description("Requests are slow but do not fail.")]
    Latency,

    [Description("The service cannot get or use database connections: pool exhausted, database down or refusing connections.")]
    DatabaseConnectivity,

    [Description("The problem started with a deployment or configuration change.")]
    BadDeployment,

    [Description("CPU, memory, threads or queues are exhausted.")]
    ResourceSaturation,
}

/// <summary>
/// The structured output of an investigation (Phase 1: produced with RunAsync&lt;Diagnosis&gt;).
/// Evals compare RootCauseService + Category against the scenario's ground truth.
/// Descriptions travel in the JSON schema the model receives, so they are prompt: keep them precise.
/// </summary>
public sealed record Diagnosis(
    [property: Description("Service where the root cause is, which may differ from the alerting service")] string RootCauseService,
    // Repeated here on purpose: the JSON schema lists only the enum names; each value's [Description] does NOT reach
    // the model (verified with MAF 1.28.0 / M.E.AI 10.11.0, see DiagnoseTests). This description is what the model reads.
    [property: Description(
        "What is wrong in the root-cause service. ApplicationError: running but failing requests because of its own code or data. " +
        "DependencyFailure: down, unreachable or timing out at network level. Latency: slow but not failing. " +
        "DatabaseConnectivity: cannot get or use database connections, including an exhausted connection pool. " +
        "BadDeployment: started with a deployment or config change. " +
        "ResourceSaturation: CPU, memory, threads or queues exhausted (database connection pools are DatabaseConnectivity). " +
        "Unknown: not enough evidence.")]
    RootCauseCategory Category,
    [property: Description("Root cause in one sentence")] string RootCause,
    [property: Description("0..1")] double Confidence,
    IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<string> SuggestedActions);

/// <summary>
/// What a remediation can do. A closed set on purpose: the model chooses from it and code rejects anything else, and
/// every member that changes the system needs human approval (AGENTS.md §6.4). Lab only.
/// There is no "clear the fault" action: the only way to do that is through the lab's control endpoint, which responder
/// code must never call (AGENTS.md §6.5). A restart is the realistic remediation, and in the lab it also resets the
/// injected state, which lives in process memory.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RemediationAction>))]
public enum RemediationAction
{
    /// <summary>Restart the service.</summary>
    RestartService,
}

/// <summary>
/// One thing that must still be true for a proposal to be safe to run. Captured when the proposal is made and re-read
/// by deterministic code right before anything changes: an approval is for the situation the human saw, not blanket
/// permission (see <see cref="RemediationProposal.ExpiresAt"/> for the other half of that rule).
/// </summary>
/// <param name="Signal">
/// What is observed, e.g. "error-rate-above-5pct". Always a symptom visible in telemetry, never the lab's own state
/// (AGENTS.md §6.5), and a stable value such as "true" or "false": a raw rate changes every second and could not be
/// compared as text.
/// </param>
/// <param name="Target">The service the signal is read from.</param>
/// <param name="Expected">The value seen when the proposal was made. Compared as text with what is observed later.</param>
public sealed record Precondition(string Signal, string Target, string Expected);

/// <summary>
/// A proposed remediation that needs human approval (Phase 3, RequestPort).
/// </summary>
/// <param name="Action">One of the allowed actions.</param>
/// <param name="Target">The service the action runs against.</param>
/// <param name="Risk">What could go wrong if it is run, in one sentence.</param>
/// <param name="Rationale">Why this action, tied to the diagnosis, in one or two sentences.</param>
/// <param name="Preconditions">What must still hold at execution time. Checked by code, never by the model.</param>
/// <param name="ExpiresAt">
/// After this instant the proposal is no longer trusted, however it was approved: the evidence behind it is stale and
/// the caller starts a new investigation. Set at creation (now + a configured time to live), not when it is shown.
/// </param>
public sealed record RemediationProposal(
    RemediationAction Action,
    string Target,
    string Risk,
    string Rationale,
    IReadOnlyList<Precondition> Preconditions,
    DateTimeOffset ExpiresAt);

/// <summary>What the human answers to a proposal.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ApprovalChoice>))]
public enum ApprovalChoice
{
    Approve,
    Reject,

    /// <summary>
    /// Approve a different action from the allowed set, against the same target. Goes through the same expiry and
    /// precondition checks as the original. Changing the target is not allowed: to disagree with the diagnosis, reject.
    /// </summary>
    Modify,
}

/// <summary>The answer that comes back through the approval port. Carries no proposal: the gate reads it from shared state.</summary>
/// <param name="ModifiedAction">Only for <see cref="ApprovalChoice.Modify"/>: must be one of <see cref="RemediationAction"/>.</param>
/// <param name="Comment">Free text from the human, kept for the incident record.</param>
public sealed record ApprovalDecision(
    ApprovalChoice Choice,
    RemediationAction? ModifiedAction = null,
    string? Comment = null);

/// <summary>How the remediation step ended. Only <see cref="Executed"/> means the system was changed.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RemediationStatus>))]
public enum RemediationStatus
{
    /// <summary>The diagnosis suggested nothing that is both allowed and safe to propose.</summary>
    NoActionProposed,

    /// <summary>The human said no.</summary>
    Rejected,

    /// <summary>The proposal was too old when the answer arrived. Nothing ran; the caller investigates again.</summary>
    Expired,

    /// <summary>A precondition no longer held when the answer arrived. Nothing ran.</summary>
    Drifted,

    /// <summary>Approved, rechecked, and the action ran.</summary>
    Executed,

    /// <summary>
    /// Approved and cleared, but running the action failed. What state the system is in is not known: a person must look.
    /// Kept apart from <see cref="Executed"/> so a failure is never recorded as a fix.
    /// </summary>
    Failed,
}

/// <summary>The output of the remediation step.</summary>
/// <param name="Proposal">The proposal as it was finally judged (after any modification); null when none was made.</param>
/// <param name="Detail">One sentence for the incident record: what happened and why.</param>
public sealed record RemediationOutcome(Diagnosis Diagnosis, RemediationStatus Status, RemediationProposal? Proposal, string Detail);
