using Microsoft.Extensions.Options;

namespace Weir.Gateway.Routing;

/// <summary>Checked at startup: a gateway with a broken route table must not start.</summary>
public sealed class GatewayOptionsValidator : IValidateOptions<GatewayOptions>
{
    /// <summary>Kestrel's default <c>MaxRequestBodySize</c>; above it Kestrel rejects the body before Weir sees it.</summary>
    private const long KestrelMaxRequestBodyBytes = 30_000_000;
    private const int MaxSerializableDepth = 64;

    /// <summary>An hour: anything longer is a misconfiguration, not a timeout.</summary>
    private const double MaxTimeoutSeconds = 3600;

    private const double MinBreakerSeconds = 0.5;

    /// <summary>Far above any measured ratio; a larger value is a typo.</summary>
    private const double MaxPromptTextFactor = 100;

    private const long MaxPromptOverheadTokens = 100_000;

    /// <summary>A day, Polly's upper bound for the sampling and break durations.</summary>
    private const double MaxBreakerSeconds = 86_400;

    public ValidateOptionsResult Validate(string? name, GatewayOptions options)
    {
        var errors = new List<string>();

        foreach (var (provider, settings) in options.Providers)
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                errors.Add($"Weir:Providers:{provider}:BaseUrl must be an absolute http(s) URL.");
            }
            else if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            {
                // A credential belongs in ApiKey, which goes into a header. HttpClient's logs and spans carry the
                // request URI, so user info or a `?key=` in BaseUrl would reach the telemetry export.
                errors.Add($"Weir:Providers:{provider}:BaseUrl must not contain user info, a query or a fragment; put the key in ApiKey.");
            }
            else if (uri.Scheme == Uri.UriSchemeHttp && !string.IsNullOrEmpty(settings.ApiKey) && !uri.IsLoopback)
            {
                errors.Add($"Weir:Providers:{provider}:BaseUrl must use https: the provider has an API key.");
            }
        }

        foreach (var (alias, targets) in options.Aliases)
        {
            if (targets.Count == 0)
            {
                errors.Add($"Weir:Aliases:{alias} needs at least one target.");
            }

            for (var i = 0; i < targets.Count; i++)
            {
                if (!options.Providers.ContainsKey(targets[i].Provider))
                {
                    errors.Add($"Weir:Aliases:{alias}:{i}:Provider '{targets[i].Provider}' is not configured under Weir:Providers.");
                }

                if (string.IsNullOrWhiteSpace(targets[i].Model))
                {
                    errors.Add($"Weir:Aliases:{alias}:{i}:Model is required.");
                }
            }
        }

        var priced = new HashSet<(string Provider, string Model)>();
        for (var i = 0; i < options.Pricing.Count; i++)
        {
            var price = options.Pricing[i];
            if (!options.Providers.ContainsKey(price.Provider))
            {
                errors.Add($"Weir:Pricing:{i}:Provider '{price.Provider}' is not configured under Weir:Providers.");
            }

            if (string.IsNullOrWhiteSpace(price.Model))
            {
                errors.Add($"Weir:Pricing:{i}:Model is required.");
            }
            else if (!priced.Add((price.Provider.ToUpperInvariant(), price.Model)))
            {
                errors.Add($"Weir:Pricing:{i} prices {price.Provider} '{price.Model}' a second time.");
            }

            if (price.InputPer1M < 0 || price.OutputPer1M < 0)
            {
                errors.Add($"Weir:Pricing:{i} prices must not be negative.");
            }
        }

        if (options.MaxRequestBodyBytes is <= 0 or > KestrelMaxRequestBodyBytes)
        {
            errors.Add($"Weir:MaxRequestBodyBytes must be between 1 and {KestrelMaxRequestBodyBytes} (Kestrel's limit).");
        }

        if (options.MaxRequestJsonValues <= 0)
        {
            errors.Add("Weir:MaxRequestJsonValues must be positive.");
        }

        if (options.MaxRequestJsonDepth is <= 0 or > MaxSerializableDepth)
        {
            errors.Add($"Weir:MaxRequestJsonDepth must be between 1 and {MaxSerializableDepth} (System.Text.Json's default serialization depth).");
        }

        if (options.MaxResponseBodyBytes is <= 0 or > int.MaxValue)
        {
            errors.Add("Weir:MaxResponseBodyBytes must be between 1 and 2147483647.");
        }

        if (options.CompletionCaps.Default <= 0)
        {
            errors.Add("Weir:CompletionCaps:Default must be positive.");
        }

        foreach (var (alias, cap) in options.CompletionCaps.Aliases)
        {
            if (cap <= 0)
            {
                errors.Add($"Weir:CompletionCaps:Aliases:{alias} must be positive.");
            }

            // A cap that applies to nothing is a typo, and the alias it was meant for would silently get the default.
            if (!options.Aliases.ContainsKey(alias))
            {
                errors.Add($"Weir:CompletionCaps:Aliases:{alias} is not configured under Weir:Aliases.");
            }
        }

        // Below 1 the reservation would be smaller than the tokens Weir itself counts.
        if (options.PromptEstimate.TextFactor is not (>= 1 and <= MaxPromptTextFactor))
        {
            errors.Add($"Weir:PromptEstimate:TextFactor must be between 1 and {MaxPromptTextFactor}.");
        }

        if (options.PromptEstimate.TokensPerRequest is < 0 or > MaxPromptOverheadTokens)
        {
            errors.Add($"Weir:PromptEstimate:TokensPerRequest must be between 0 and {MaxPromptOverheadTokens}.");
        }

        if (options.PromptEstimate.TokensPerMessage is < 0 or > MaxPromptOverheadTokens)
        {
            errors.Add($"Weir:PromptEstimate:TokensPerMessage must be between 0 and {MaxPromptOverheadTokens}.");
        }

        if (options.EstimatorExactCountMaxChars <= 0)
        {
            errors.Add("Weir:EstimatorExactCountMaxChars must be positive.");
        }

        if (options.Timeouts.AttemptSeconds is not (> 0 and <= MaxTimeoutSeconds))
        {
            errors.Add($"Weir:Timeouts:AttemptSeconds must be greater than 0 and at most {MaxTimeoutSeconds}.");
        }

        if (options.Timeouts.OverallSeconds is not (> 0 and <= MaxTimeoutSeconds))
        {
            errors.Add($"Weir:Timeouts:OverallSeconds must be greater than 0 and at most {MaxTimeoutSeconds}.");
        }
        else if (options.Timeouts.OverallSeconds <= options.Timeouts.AttemptSeconds)
        {
            // Otherwise the deadline always cuts a hanging attempt first. That isn't the provider's failure, so the
            // breaker would never open for a provider that hangs.
            errors.Add("Weir:Timeouts:OverallSeconds must be greater than Weir:Timeouts:AttemptSeconds.");
        }

        if (options.Timeouts.ConnectSeconds is not (> 0 and <= MaxTimeoutSeconds))
        {
            errors.Add($"Weir:Timeouts:ConnectSeconds must be greater than 0 and at most {MaxTimeoutSeconds}.");
        }

        if (options.Timeouts.BodyReadSeconds is not (> 0 and <= MaxTimeoutSeconds))
        {
            errors.Add($"Weir:Timeouts:BodyReadSeconds must be greater than 0 and at most {MaxTimeoutSeconds}.");
        }

        if (options.Timeouts.MinRequestBodyBytesPerSecond is not > 0)
        {
            errors.Add("Weir:Timeouts:MinRequestBodyBytesPerSecond must be positive.");
        }

        // Polly's own limits: it refuses smaller windows and throughputs.
        var breaker = options.CircuitBreaker;
        if (breaker.FailureRatio is not (> 0 and <= 1))
        {
            errors.Add("Weir:CircuitBreaker:FailureRatio must be greater than 0 and at most 1.");
        }

        if (breaker.SamplingSeconds is not (>= MinBreakerSeconds and <= MaxBreakerSeconds))
        {
            errors.Add($"Weir:CircuitBreaker:SamplingSeconds must be between {MinBreakerSeconds} and {MaxBreakerSeconds}.");
        }

        if (breaker.MinimumThroughput < 2)
        {
            errors.Add("Weir:CircuitBreaker:MinimumThroughput must be at least 2.");
        }

        if (breaker.BreakSeconds is not (>= MinBreakerSeconds and <= MaxBreakerSeconds))
        {
            errors.Add($"Weir:CircuitBreaker:BreakSeconds must be between {MinBreakerSeconds} and {MaxBreakerSeconds}.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
