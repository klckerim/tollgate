using System.Net;
using Weir.Gateway.Auth;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Acceptance criterion 16b: the per-IP limit before authentication and the forwarded-headers trust rules
/// (SPEC §5.3, §7). Requests without a key are answered 401 by authorization, after the limiter, so 401 means
/// "admitted" and 429 means "limited"; no database is needed.
/// </summary>
public sealed class ClientIpRateLimitTests
{
    private const string Peer = "198.51.100.7";
    private const string ProxyPeer = "10.0.0.1";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ip_limit_rejects_before_the_tenant_lookup()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(permits: 1));
        using var client = app.CreateClient();
        var key = ApiKeys.Generate().Key;

        using var first = await SendAsync(client, "/v1/models", Peer, key: key);
        using var second = await SendAsync(client, "/v1/models", Peer, key: ApiKeys.Generate().Key);

        // The first key was looked up and the database is down; the second never got that far.
        await OpenAiErrorAssert.HasErrorAsync(first, HttpStatusCode.ServiceUnavailable, "api_error", "service_unavailable");
        await OpenAiErrorAssert.HasErrorAsync(second, HttpStatusCode.TooManyRequests, "rate_limit_error", "rate_limited");
        var retryAfter = second.Headers.RetryAfter?.Delta;
        Assert.NotNull(retryAfter);
        Assert.InRange(retryAfter.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData("/nope")]
    [InlineData("/health/live")]
    [InlineData("//v1/models")]
    public async Task Keys_outside_v1_are_never_looked_up(string path)
    {
        // Outside /v1 the per-IP limiter doesn't run, so a key there must not reach the tenant cache or the database
        // (security review of step 7). The database is down: a lookup would answer 503 or log a failure.
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(permits: 1));
        using var client = app.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var response = await SendAsync(client, path, Peer, key: ApiKeys.Generate().Key);
            Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }
    }

    [Fact]
    public async Task Different_client_ips_have_separate_buckets()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(permits: 1));
        using var client = app.CreateClient();

        using var first = await SendAsync(client, "/v1/models", Peer);
        using var second = await SendAsync(client, "/v1/models", Peer);
        using var other = await SendAsync(client, "/v1/models", "198.51.100.8");

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, other.StatusCode);
    }

    [Fact]
    public async Task Forwarded_for_is_ignored_when_forwarded_headers_are_disabled()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(permits: 1));
        using var client = app.CreateClient();

        using var first = await SendAsync(client, "/v1/models", Peer, forwardedFor: "203.0.113.1");
        using var second = await SendAsync(client, "/v1/models", Peer, forwardedFor: "203.0.113.2");

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Theory]
    [InlineData("10.0.0.0/8", ProxyPeer)]
    // Kestrel on a dual-stack socket reports IPv4 peers as IPv4-mapped IPv6.
    [InlineData("10.0.0.0/8", "::ffff:10.0.0.1")]
    // Production on Container Apps trusts every address (SPEC §5.3): only ForwardLimit = 1 stops a spoofed entry.
    [InlineData("0.0.0.0/0", ProxyPeer)]
    [InlineData("::/0", "2001:db8::1")]
    public async Task Client_entries_left_of_the_proxy_entry_do_not_change_the_partition(string knownNetwork, string proxyPeer)
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, ForwardingSettings(knownNetwork));
        using var client = app.CreateClient();

        using var first = await SendAsync(client, "/v1/models", proxyPeer, forwardedFor: "1.1.1.1, 203.0.113.1");
        using var spoofed = await SendAsync(client, "/v1/models", proxyPeer, forwardedFor: "2.2.2.2, 203.0.113.1");
        // The proxy's own entry is applied: another real client gets its own bucket.
        using var otherClient = await SendAsync(client, "/v1/models", proxyPeer, forwardedFor: "1.1.1.1, 203.0.113.2");

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofed.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, otherClient.StatusCode);
    }

    [Fact]
    public async Task Forwarded_for_from_an_untrusted_peer_is_ignored()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, ForwardingSettings("10.0.0.0/8"));
        using var client = app.CreateClient();

        using var first = await SendAsync(client, "/v1/models", Peer, forwardedFor: "203.0.113.1");
        using var second = await SendAsync(client, "/v1/models", Peer, forwardedFor: "203.0.113.2");

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public void Enabling_forwarded_headers_without_known_networks_fails_at_startup()
    {
        var settings = Settings(permits: 1);
        settings["Weir:ForwardedHeaders:Enabled"] = "true";
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("KnownNetworks must list the trusted proxies", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_known_network_that_is_not_a_cidr_range_fails_at_startup()
    {
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, ForwardingSettings("10.0.0.0/33"));

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("'10.0.0.0/33' is not a CIDR range", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("::/0")]
    public void A_forward_limit_above_1_with_a_catch_all_known_network_fails_at_startup(string knownNetwork)
    {
        var settings = ForwardingSettings(knownNetwork);
        settings["Weir:ForwardedHeaders:ForwardLimit"] = "2";
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);

        var exception = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("ForwardLimit must be 1 when KnownNetworks contains a /0 range", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_forward_limit_above_1_with_a_narrow_known_network_starts()
    {
        var settings = ForwardingSettings("10.0.0.0/8");
        settings["Weir:ForwardedHeaders:ForwardLimit"] = "2";
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);
        using var client = app.CreateClient();

        using var response = await SendAsync(client, "/health/live", Peer);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_are_not_ip_limited()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(permits: 1));
        using var client = app.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var live = await SendAsync(client, "/health/live", Peer);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        }

        using var models = await SendAsync(client, "/v1/models", Peer);
        Assert.Equal(HttpStatusCode.Unauthorized, models.StatusCode);
    }

    private static Dictionary<string, string?> Settings(int permits)
    {
        var settings = TestSettings.Gateway();
        settings["Weir:IpRateLimit:PermitsPerMinute"] = permits.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return settings;
    }

    private static Dictionary<string, string?> ForwardingSettings(string knownNetwork)
    {
        var settings = Settings(permits: 1);
        settings["Weir:ForwardedHeaders:Enabled"] = "true";
        settings["Weir:ForwardedHeaders:KnownNetworks:0"] = knownNetwork;
        return settings;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client, string path, string peer, string? forwardedFor = null, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(TestPeerAddressStartupFilter.Header, peer);
        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }

        if (key is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        }

        return await client.SendAsync(request, CancellationToken);
    }
}
