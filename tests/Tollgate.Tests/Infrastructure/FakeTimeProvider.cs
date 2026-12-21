namespace Tollgate.Tests.Infrastructure;

/// <summary>A clock that stays where the test puts it. Hand-written: no extra test packages (CLAUDE.md).</summary>
public sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public void Advance(TimeSpan by) => UtcNow += by;
}
