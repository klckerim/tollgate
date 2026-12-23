using Weir.Gateway.Data;

namespace Weir.Tests.Unit;

public sealed class DatabaseOptionsTests
{
    [Fact]
    public void Migration_retry_delay_doubles_after_each_failure_up_to_the_cap()
    {
        var options = new DatabaseOptions();

        var delays = Enumerable.Range(1, 7).Select(options.MigrationRetryDelayAfter).Select(d => d.TotalSeconds);

        Assert.Equal([5, 10, 20, 40, 60, 60, 60], delays);
    }

    [Fact]
    public void Migration_retry_delay_never_exceeds_the_cap_even_after_many_failures()
    {
        var options = new DatabaseOptions
        {
            MigrationRetryDelay = TimeSpan.FromSeconds(3),
            MigrationRetryMaxDelay = TimeSpan.FromSeconds(3),
        };

        Assert.Equal(TimeSpan.FromSeconds(3), options.MigrationRetryDelayAfter(1));
        Assert.Equal(TimeSpan.FromSeconds(3), options.MigrationRetryDelayAfter(int.MaxValue));
    }
}
