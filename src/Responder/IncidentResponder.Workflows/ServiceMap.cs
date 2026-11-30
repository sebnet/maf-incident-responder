using System.Diagnostics.CodeAnalysis;

namespace IncidentResponder.Workflows;

/// <summary>
/// Which services exist and who calls whom. Deterministic knowledge, so it lives in code: the triage prompt is built from
/// it and the validator checks against it. TODO(F4): derive it from Tempo's service-graph metrics (see docs/PLAN.md, ideas).
/// Only services with telemetry are here. Postgres and Redis are resources of a service, and loadgen is never a root cause.
/// </summary>
public static class ServiceMap
{
    private sealed record Entry(string Name, string Description, string[] Calls);

    private static readonly Entry[] Entries =
    [
        new("orders-api", "receives orders, calls catalog-api for prices, stores orders in Postgres", ["catalog-api"]),
        new("catalog-api", "product catalog, keeps its data in Redis", []),
    ];

    /// <summary>The services a hypothesis can be about.</summary>
    public static IReadOnlyList<string> Services { get; } = [.. Entries.Select(e => e.Name)];

    /// <summary>The canonical name of a service (trimmed, any casing), or false when it is not a service of the system.</summary>
    public static bool TryNormalize(string? name, [NotNullWhen(true)] out string? canonical)
    {
        canonical = Entries.FirstOrDefault(e => string.Equals(e.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))?.Name;
        return canonical is not null;
    }

    /// <summary>The services this one calls. Empty for an unknown service.</summary>
    public static IReadOnlyList<string> DependenciesOf(string service) =>
        Entries.FirstOrDefault(e => string.Equals(e.Name, service, StringComparison.OrdinalIgnoreCase))?.Calls ?? [];

    /// <summary>One line per service, for the prompt.</summary>
    public static string Describe() =>
        string.Join('\n', Entries.Select(e => $"- {e.Name}: {e.Description}."));
}
