namespace IncidentResponder.Workflows;

/// <summary>Which kinds of investigator exist in the graph. One source of truth for the triage prompt and its validator.</summary>
public static class Investigators
{
    /// <summary>
    /// The kinds that can be checked today. Database, Deployment and Resources are in <see cref="InvestigatorKind"/> but have
    /// no investigator: nothing in our tools can look at connection pools, deploy history or resource metrics yet, so an
    /// investigator for them would have nothing to check. Add a kind here together with the tool that makes it checkable.
    /// </summary>
    public static IReadOnlyList<InvestigatorKind> Available { get; } = [InvestigatorKind.Application, InvestigatorKind.Dependencies];
}
