using Weir.Gateway.Admin;

namespace Weir.Tests.Unit;

public sealed class AdminTenantsTests
{
    [Theory]
    [InlineData(1_000, 300, 200, 500)]
    [InlineData(1_000, 900, 200, 0)]
    [InlineData(1_000, long.MaxValue, long.MaxValue, 0)] // used_tokens saturates; the sum must not wrap around
    [InlineData(long.MaxValue, 0, 0, long.MaxValue)]
    public void Remaining_is_limit_minus_used_minus_reserved_never_below_0(long limit, long used, long reserved, long expected)
    {
        Assert.Equal(expected, AdminTenants.Remaining(limit, used, reserved));
    }
}
