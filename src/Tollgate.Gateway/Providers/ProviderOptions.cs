namespace Tollgate.Gateway.Providers;

/// <summary>One upstream provider under <c>Tollgate:Providers:&lt;name&gt;</c> (SPEC §5.5).</summary>
public sealed class ProviderOptions
{
    /// <summary>The provider's OpenAI-compatible base URL, e.g. <c>https://api.groq.com/openai/v1</c>.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Sent as <c>Authorization: Bearer</c>; from environment variables or user-secrets, never committed.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// <see cref="BaseUrl"/> ending with <c>/</c>, so the relative path <c>chat/completions</c> resolves below it for
    /// both <c>…/openai/v1</c> and <c>…/v1beta/openai/</c>.
    /// </summary>
    public static Uri NormalizeBaseUrl(string baseUrl) =>
        new(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
}
