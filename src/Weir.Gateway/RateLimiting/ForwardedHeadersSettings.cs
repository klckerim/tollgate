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

        foreach (var network in options.KnownNetworks)
        {
            if (!IPNetwork.TryParse(network, out _))
            {
                failures.Add($"{ForwardedHeadersSettings.SectionName}:KnownNetworks: '{network}' is not a CIDR range.");
            }
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
