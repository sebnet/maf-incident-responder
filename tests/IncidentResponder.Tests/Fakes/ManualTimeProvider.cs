namespace IncidentResponder.Tests.Fakes;

/// <summary>A clock that only moves when a test says so: "the human took 11 minutes to answer" without waiting for it.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
