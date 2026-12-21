using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Tollgate.Gateway.Routing;

namespace Tollgate.Gateway.Providers;

/// <summary>What came back from one upstream call; the body is kept as bytes so it can be returned unchanged.</summary>
public sealed record UpstreamResponse(int StatusCode, string? ContentType, RetryConditionHeaderValue? RetryAfter, byte[] Body);

/// <summary>Sends one chat-completion attempt to one target (ADR-0001).</summary>
public sealed class ProviderForwarder(IHttpClientFactory clientFactory, IOptions<GatewayOptions> options)
{
    private static readonly MediaTypeHeaderValue Json = new("application/json");

    /// <summary>
    /// Rewrites <c>model</c> to the target's model id and posts the body to <c>chat/completions</c> with the provider's
    /// key. Only allow-listed headers are sent (ADR-0001); the client's headers are never copied.
    /// </summary>
    public async Task<UpstreamResponse> SendAsync(RouteTarget target, JsonObject body, CancellationToken cancellationToken)
    {
        body["model"] = target.Model;
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
        content.Headers.ContentType = Json;
        using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions") { Content = content };

        var apiKey = options.Value.Providers[target.Provider].ApiKey;
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        var client = clientFactory.CreateClient(ProviderClients.ClientName(target.Provider));
        using var response = await client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return new UpstreamResponse(
            (int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), response.Headers.RetryAfter, responseBody);
    }
}
