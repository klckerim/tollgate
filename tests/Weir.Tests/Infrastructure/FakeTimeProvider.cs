namespace Weir.Tests.Infrastructure;

/// <summary>
/// A clock that stays where the test puts it; its timers are real (it doesn't override <c>CreateTimer</c>), so
/// timeouts still expire on the wall clock. Tests that must drive the gateway's timers (attempt timeout, overall
/// deadline) use <c>Microsoft.Extensions.Time.Testing.FakeTimeProvider</c> and advance time themselves.
/// </summary>
public sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public void Advance(TimeSpan by) => UtcNow += by;
}
