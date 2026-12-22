using System.Net;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.RateLimiting;

/// <summary>
/// <c>Weir:ForwardedHeaders</c> (SPEC §5.3). Off by default: the client IP is then the TCP peer. Turn it on only
/// where clients can reach the app solely through the proxies listed in <see cref="KnownNetworks"/>.
/// </summary>
public sealed class ForwardedHeadersSettings
{
    public const string SectionName = "Weir:ForwardedHeaders";

    public bool Enabled { get; set; }

    /// <summary>How many <c>X-Forwarded-For</c> entries to use, from the right. 1 = only the trusted proxy's entry.</summary>
    public int ForwardLimit { get; set; } = 1;

    /// <summary>CIDR ranges of trusted proxies. Required when <see cref="Enabled"/>: trust is never implied.</summary>
    public List<string> KnownNetworks { get; set; } = [];
}

public sealed class ForwardedHeadersSettingsValidator : IValidateOptions<ForwardedHeadersSettings>
{
    public ValidateOptionsResult Validate(string? name, ForwardedHeadersSettings options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.ForwardLimit < 1)
        {
            failures.Add($"{ForwardedHeadersSettings.SectionName}:ForwardLimit must be at least 1.");
        }

        if (options.Enabled && options.KnownNetworks.Count == 0)
        {
            failures.Add(
                $"{ForwardedHeadersSettings.SectionName}:KnownNetworks must list the trusted proxies' networks when "
                + "Enabled is true. In environment variables a list is indexed: "
                + "Weir__ForwardedHeaders__KnownNetworks__0=..., __1=....");
        }

        var trustsEveryAddress = false;
        foreach (var network in options.KnownNetworks)
        {
            if (!IPNetwork.TryParse(network, out var parsed))
            {
                failures.Add($"{ForwardedHeadersSettings.SectionName}:KnownNetworks: '{network}' is not a CIDR range.");
            }
            else if (parsed.PrefixLength == 0)
            {
                trustsEveryAddress = true;
            }
        }

        // With a /0 range every hop counts as trusted, so with ForwardLimit > 1 the entries a client wrote to the left
        // of the proxy's would pick the partition (SPEC §5.3).
        if (trustsEveryAddress && options.ForwardLimit > 1)
        {
            failures.Add(
                $"{ForwardedHeadersSettings.SectionName}:ForwardLimit must be 1 when KnownNetworks contains a /0 range: "
                + "otherwise clients choose their own X-Forwarded-For entry.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
