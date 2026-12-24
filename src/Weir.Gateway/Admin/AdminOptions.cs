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

/// <summary>
/// <c>Weir:Admin:MockControl</c> (SPEC §14.4, §14.5). Targets are keyed <c>a</c> / <c>b</c>; a target counts once both
/// its <see cref="MockControlTarget.BaseUrl"/> and <see cref="MockControlTarget.Token"/> are set.
/// </summary>
public sealed class MockControlOptions
{
    public const int MinTimeoutSeconds = 1;

    public const int MaxTimeoutSeconds = 60;

    /// <summary>MockProvider refuses a shorter control token (<c>MockEndpoints.MinControlTokenLength</c>).</summary>
    public const int MinTokenLength = 16;

    /// <summary>The only target names, in the order the Console lists them; <c>a</c> is the default.</summary>
    public static readonly IReadOnlyList<string> TargetNames = ["a", "b"];

    public Dictionary<string, MockControlTarget> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>The configured targets by their canonical (lowercase) name, in <see cref="TargetNames"/> order.</summary>
    public IReadOnlyList<(string Name, MockControlTarget Target)> Configured =>
        [.. TargetNames
            .Select(name => (Name: name, Target: Targets.GetValueOrDefault(name)))
            .Where(t => t.Target is { IsConfigured: true })
            .Select(t => (t.Name, t.Target!))];

    /// <summary>Whether <c>/admin/chaos/*</c> exists: at least one configured target.</summary>
    public bool IsEnabled => Configured.Count > 0;
}

public sealed class MockControlTarget
{
    /// <summary>MockProvider's root URL (the control endpoint is <c>{BaseUrl}/_control/mode</c>).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>MockProvider's control token. Sent only from the gateway to MockProvider; never returned or logged.</summary>
    public string? Token { get; set; }

    public bool IsConfigured => !string.IsNullOrEmpty(BaseUrl) && !string.IsNullOrEmpty(Token);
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

        var errors = ValidateMockControl(options.MockControl);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    /// <summary>
    /// The chaos targets (SPEC §14.4). A half-configured target fails rather than silently disappearing from the
    /// chaos panel, and the token, which always goes along, never travels in clear text off the machine.
    /// </summary>
    private static List<string> ValidateMockControl(MockControlOptions mockControl)
    {
        const string section = $"{AdminOptions.SectionName}:MockControl";
        var errors = new List<string>();
        if (mockControl.TimeoutSeconds is < MockControlOptions.MinTimeoutSeconds or > MockControlOptions.MaxTimeoutSeconds)
        {
            errors.Add($"{section}:TimeoutSeconds must be between {MockControlOptions.MinTimeoutSeconds} and {MockControlOptions.MaxTimeoutSeconds}.");
        }

        foreach (var (name, target) in mockControl.Targets)
        {
            var prefix = $"{section}:Targets:{name}";
            if (!MockControlOptions.TargetNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{prefix}: the target name must be one of: {string.Join(", ", MockControlOptions.TargetNames)}.");
                continue;
            }

            var hasUrl = !string.IsNullOrEmpty(target.BaseUrl);
            var hasToken = !string.IsNullOrEmpty(target.Token);
            if (!hasUrl && !hasToken)
            {
                continue;
            }

            if (hasUrl != hasToken)
            {
                errors.Add($"{prefix} needs both BaseUrl and Token.");
                continue;
            }

            // The messages name the setting, never the value.
            if (!Uri.TryCreate(target.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add($"{prefix}:BaseUrl must be an absolute http(s) URL.");
            }
            else if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                // Spans and HttpClient logs carry the request URI.
                errors.Add($"{prefix}:BaseUrl must not contain user info, a query or a fragment.");
            }
            else if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            {
                errors.Add($"{prefix}:BaseUrl must use https unless it is a loopback address: the control token goes along.");
            }

            var token = target.Token!;
            if (token.Length < MockControlOptions.MinTokenLength || token.Trim().Length != token.Length)
            {
                errors.Add($"{prefix}:Token must be at least {MockControlOptions.MinTokenLength} characters without surrounding whitespace.");
            }
            else if (token.Any(c => c is < '!' or > '~'))
            {
                // It goes into a header: a CR/LF or a non-ASCII character would fail every call with a 500.
                errors.Add($"{prefix}:Token must contain only printable ASCII characters without spaces.");
            }
        }

        return errors;
    }
}
