using Weir.Gateway.Budget;

namespace Weir.Tests.Unit;

public sealed class BudgetOptionsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(60)]
    public void Timeout_between_1_and_60_seconds_passes(int seconds)
    {
        Assert.True(new BudgetOptionsValidator().Validate(null, new BudgetOptions { TimeoutSeconds = seconds }).Succeeded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(61)]
    [InlineData(10_000_000)] // CancellationTokenSource would throw at the first settle, not at startup.
    public void Timeout_outside_1_to_60_seconds_fails(int seconds)
    {
        var result = new BudgetOptionsValidator().Validate(null, new BudgetOptions { TimeoutSeconds = seconds });

        Assert.True(result.Failed);
        Assert.Contains("Weir:Budget:TimeoutSeconds", result.FailureMessage, StringComparison.Ordinal);
    }
}
