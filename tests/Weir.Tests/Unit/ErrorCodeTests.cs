using System.Text.RegularExpressions;
using Weir.Gateway.Endpoints;

namespace Weir.Tests.Unit;

public sealed partial class ErrorCodeTests
{
    [Fact]
    public void Every_error_code_is_unique_lowercase_snake_case()
    {
        var values = ErrorCode.All.Select(c => c.Value).ToList();

        Assert.NotEmpty(values);
        Assert.Equal(values.Count, values.Distinct(StringComparer.Ordinal).Count());
        Assert.All(values, v => Assert.Matches(SnakeCase(), v));
    }

    [Fact]
    public void TryParse_returns_the_defined_instance_and_is_case_sensitive()
    {
        Assert.True(ErrorCode.TryParse("budget_exceeded", out var code));
        Assert.Same(ErrorCode.BudgetExceeded, code);
        Assert.False(ErrorCode.TryParse("BUDGET_EXCEEDED", out _));
        Assert.False(ErrorCode.TryParse("", out _));
        Assert.False(ErrorCode.TryParse(null, out _));
    }

    [GeneratedRegex("^[a-z]+(_[a-z]+)*$")]
    private static partial Regex SnakeCase();
}
