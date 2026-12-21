using Microsoft.Extensions.Options;

namespace Tollgate.Gateway.Routing;

/// <summary>Checked at startup: a gateway with a broken route table must not start.</summary>
public sealed class GatewayOptionsValidator : IValidateOptions<GatewayOptions>
{
    public ValidateOptionsResult Validate(string? name, GatewayOptions options)
    {
        var errors = new List<string>();

        foreach (var (provider, settings) in options.Providers)
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                errors.Add($"Tollgate:Providers:{provider}:BaseUrl must be an absolute http(s) URL.");
            }
        }

        foreach (var (alias, targets) in options.Aliases)
        {
            if (targets.Count == 0)
            {
                errors.Add($"Tollgate:Aliases:{alias} needs at least one target.");
            }

            for (var i = 0; i < targets.Count; i++)
            {
                if (!options.Providers.ContainsKey(targets[i].Provider))
                {
                    errors.Add($"Tollgate:Aliases:{alias}:{i}:Provider '{targets[i].Provider}' is not configured under Tollgate:Providers.");
                }

                if (string.IsNullOrWhiteSpace(targets[i].Model))
                {
                    errors.Add($"Tollgate:Aliases:{alias}:{i}:Model is required.");
                }
            }
        }

        if (options.MaxRequestBodyBytes <= 0)
        {
            errors.Add("Tollgate:MaxRequestBodyBytes must be positive.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
