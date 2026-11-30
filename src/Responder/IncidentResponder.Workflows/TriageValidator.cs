using IncidentResponder.Core;

namespace IncidentResponder.Workflows;

/// <summary>
/// Plain code that cleans what the triage model proposed. The model judges what looks suspicious; code enforces what is
/// known for certain (AGENTS.md section 6.1): which services exist, who calls whom, and how many hypotheses are allowed.
/// </summary>
public static class TriageValidator
{
    /// <summary>
    /// Upper bound, like every tool: each hypothesis becomes investigator work. With two kinds and two services there can
    /// be at most four distinct hypotheses, so this only starts to cut once more kinds or services exist.
    /// </summary>
    public const int MaxHypotheses = 5;

    public static IReadOnlyList<Hypothesis> Clean(Alert alert, IEnumerable<Hypothesis>? proposed)
    {
        ArgumentNullException.ThrowIfNull(alert);

        // The model's own hypotheses, minus the ones that cannot be investigated: unknown services (invented, or loadgen,
        // which is never a root cause), kinds no investigator exists for, and empty statements. First one wins when the
        // same check is proposed twice.
        var valid = new List<Hypothesis>();
        foreach (var hypothesis in proposed ?? [])
        {
            if (hypothesis is null
                || !Investigators.Available.Contains(hypothesis.Kind)
                || !ServiceMap.TryNormalize(hypothesis.Service, out var service)
                || string.IsNullOrWhiteSpace(hypothesis.Statement))
            {
                continue;
            }

            if (!valid.Any(v => v.Kind == hypothesis.Kind && v.Service == service))
            {
                valid.Add(hypothesis with { Service = service, Statement = hypothesis.Statement.Trim() });
            }
        }

        var result = new List<Hypothesis>();

        // Always look at what the alerting service calls: the root cause is often not in the service that alerts, and a
        // plausible hint from the model (or from memory) must not be able to talk the investigation out of checking.
        // These come first so the cap below can never drop them. The model's own wording is kept when it proposed the same.
        if (ServiceMap.TryNormalize(alert.Service, out var alerting))
        {
            foreach (var dependency in ServiceMap.DependenciesOf(alerting))
            {
                result.Add(valid.FirstOrDefault(v => v.Kind == InvestigatorKind.Dependencies && v.Service == dependency)
                    ?? new Hypothesis(InvestigatorKind.Dependencies, dependency, $"{dependency}, which {alerting} calls, is failing or slow."));
            }
        }

        result.AddRange(valid.Where(v => !result.Contains(v)));

        // Nothing usable at all (a service without dependencies and a useless answer, or an unknown service): investigate
        // the alerting service itself rather than nothing.
        if (result.Count == 0)
        {
            result.Add(new Hypothesis(InvestigatorKind.Application, alerting ?? alert.Service, $"The alert on {alert.Service} has a cause in {alert.Service} itself."));
        }

        return [.. result.Take(MaxHypotheses)];
    }
}
