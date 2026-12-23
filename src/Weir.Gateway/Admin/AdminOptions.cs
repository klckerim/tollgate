using Microsoft.Extensions.Options;

namespace Weir.Gateway.Admin;

/// <summary>
/// <c>Weir:Admin</c> (SPEC §14.3, §14.4): the operator surface behind <c>/admin</c>. Without <see cref="ApiKey"/> none
/// of it exists.
/// </summary>
public sealed class AdminOptions
{
    public const string SectionName = "Weir:Admin";

    public const int MinApiKeyLength = 32;

    /// <summary>
    /// The shared admin key. Unset or empty → <c>/admin</c> answers 404. Never logged or returned; requests are compared
    /// against its SHA-256 (<see cref="AdminKeyHash"/>).
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>The Aspire dashboard's base URL, for trace links in the Console; null if unknown.</summary>
    public string? DashboardUrl { get; set; }

    /// <summary>MockProvider control targets for the chaos switch (SPEC §14.4). Unconfigured in production.</summary>
    public MockControlOptions MockControl { get; set; } = new();

    public bool IsEnabled => !string.IsNullOrEmpty(ApiKey);

    /// <summary>Whether the configuration enables <c>/admin</c>, read before the options are built.</summary>
    public static bool IsEnabledIn(IConfiguration configuration) =>
        !string.IsNullOrEmpty(configuration[$"{SectionName}:{nameof(ApiKey)}"]);
}

/// <summary><c>Weir:Admin:MockControl</c>. Targets are keyed <c>a</c> / <c>b</c> (SPEC §14.5).</summary>
public sealed class MockControlOptions
{
    public Dictionary<string, MockControlTarget> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int TimeoutSeconds { get; set; } = 5;
}

public sealed class MockControlTarget
{
    public string? BaseUrl { get; set; }

    public string? Token { get; set; }
}

/// <summary>Checked at startup when <c>/admin</c> is enabled.</summary>
public sealed class AdminOptionsValidator : IValidateOptions<AdminOptions>
{
    public ValidateOptionsResult Validate(string? name, AdminOptions options)
    {
        if (!options.IsEnabled)
        {
            return ValidateOptionsResult.Success;
        }

        // The messages name the setting, never the value.
        var key = options.ApiKey!;
        if (key.Length < AdminOptions.MinApiKeyLength)
        {
            return ValidateOptionsResult.Fail(
                $"{AdminOptions.SectionName}:ApiKey must be at least {AdminOptions.MinApiKeyLength} characters.");
        }

        if (key.Trim().Length != key.Length)
        {
            return ValidateOptionsResult.Fail(
                $"{AdminOptions.SectionName}:ApiKey must not start or end with whitespace.");
        }

        if (options.DashboardUrl is { Length: > 0 } dashboardUrl
            && !(Uri.TryCreate(dashboardUrl, UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                 && uri.UserInfo.Length == 0))
        {
            // The Console renders it as a link: no other scheme, and no credentials in it.
            return ValidateOptionsResult.Fail(
                $"{AdminOptions.SectionName}:DashboardUrl must be an absolute http(s) URL without user info.");
        }

        return ValidateOptionsResult.Success;
    }
}
