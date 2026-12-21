using Microsoft.Extensions.Options;

namespace Weir.Gateway.Budget;

/// <summary>The <c>Weir:Budget</c> configuration section.</summary>
public sealed class BudgetOptions
{
    public const string SectionName = "Weir:Budget";

    /// <summary>
    /// How long one budget statement (reserve, or settle / release with its usage-log row) may run once sent. They
    /// don't follow the request's cancellation, so this is what bounds them (SPEC §5.4, ADR-0002).
    /// </summary>
    public int TimeoutSeconds { get; set; } = 5;

    public TimeSpan Timeout => TimeSpan.FromSeconds(TimeoutSeconds);
}

/// <summary>Checked at startup.</summary>
public sealed class BudgetOptionsValidator : IValidateOptions<BudgetOptions>
{
    public const int MaxTimeoutSeconds = 60;

    public ValidateOptionsResult Validate(string? name, BudgetOptions options) =>
        options.TimeoutSeconds is > 0 and <= MaxTimeoutSeconds
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"Weir:Budget:TimeoutSeconds must be between 1 and {MaxTimeoutSeconds}.");
}
