namespace Weir.Tests.Infrastructure;

/// <summary>
/// A wall clock that stays where the test puts it, with real timers: it doesn't override <c>CreateTimer</c> or
/// <c>GetTimestamp</c>, so the gateway's attempt timeouts, deadline and breaker still expire in real time. The default
/// clock of <see cref="BudgetGateway"/>, for tests that need a known date and let a short timeout fire on its own.
/// A test that must decide in which phase a timer fires drives it instead, with
/// <c>Microsoft.Extensions.Time.Testing.FakeTimeProvider</c>, whose timers fire only on <c>Advance</c>.
/// </summary>
public sealed class FixedDateClock(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;
}
