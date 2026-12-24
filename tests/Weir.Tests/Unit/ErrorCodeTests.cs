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

    // The Console's outcome filter keeps its own copy of the list (src/Weir.Console/src/api/errorCodes.ts); this keeps
    // the two in step, order included, so a new code shows up in the filter.
    [Fact]
    public void Console_error_code_list_matches_the_gateway()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Weir.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory.FullName, "src", "Weir.Console", "src", "api", "errorCodes.ts"));
        var list = ConsoleList().Match(source);
        Assert.True(list.Success, "errorCodes.ts has no `export const errorCodes = [ ... ]`.");
        var consoleCodes = QuotedValue().Matches(list.Groups["items"].Value).Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(ErrorCode.All.Select(c => c.Value), consoleCodes);
    }

    [GeneratedRegex("^[a-z]+(_[a-z]+)*$")]
    private static partial Regex SnakeCase();

    [GeneratedRegex(@"export const errorCodes = \[(?<items>[^\]]*)\]", RegexOptions.Singleline)]
    private static partial Regex ConsoleList();

    [GeneratedRegex("'([^']*)'")]
    private static partial Regex QuotedValue();
}
