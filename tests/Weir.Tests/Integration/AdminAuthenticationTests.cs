using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Weir.Gateway.Admin;
using Weir.Gateway.Auth;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Console criteria C1–C3 (SPEC §14.3, §14.9): the admin key and how <c>/admin</c> stays out of <c>/v1</c>'s metering.</summary>
public sealed class AdminAuthenticationTests(PostgresFixture postgres)
{
    public const string AdminKey = "test-admin-key-0123456789abcdefghijklmnop";

    private const string Peer = "198.51.100.9";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>The gateway's test settings plus an admin key.</summary>
    public static Dictionary<string, string?> Settings(string? adminKey = AdminKey)
    {
        var settings = TestSettings.Gateway();
        settings["Weir:Admin:ApiKey"] = adminKey;
        return settings;
    }

    [Fact]
    public async Task Admin_info_with_the_admin_key_returns_200()
    {
        var settings = Settings();
        settings["Weir:Admin:DashboardUrl"] = "https://localhost:17000";
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);
        using var client = ClientWithKey(app, AdminKey);

        using var response = await client.GetAsync("/admin/info", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(
            ["chaosEnabled", "dashboardUrl"],
            body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("https://localhost:17000", body.RootElement.GetProperty("dashboardUrl").GetString());
        Assert.False(body.RootElement.GetProperty("chaosEnabled").GetBoolean());
    }

    [Fact]
    public async Task Admin_info_reports_chaos_enabled_when_a_mock_control_target_is_configured()
    {
        var settings = Settings();
        settings["Weir:Admin:MockControl:Targets:a:BaseUrl"] = "http://localhost:5090";
        settings["Weir:Admin:MockControl:Targets:a:Token"] = "mock-control-token";
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);
        using var client = ClientWithKey(app, AdminKey);

        using var response = await client.GetAsync("/admin/info", CancellationToken);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("dashboardUrl").ValueKind);
        Assert.True(body.RootElement.GetProperty("chaosEnabled").GetBoolean());
    }

    [Fact]
    public void Half_configured_mock_control_target_fails_at_startup()
    {
        // Since SPEC v0.29 (Console step 5): a target with a BaseUrl but no Token would silently drop out of the chaos
        // panel, so the gateway refuses to start instead.
        var settings = Settings();
        settings["Weir:Admin:MockControl:Targets:a:BaseUrl"] = "http://localhost:5090";
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, settings);

        var failure = app.StartupFailure();

        Assert.Contains(nameof(OptionsValidationException), failure, StringComparison.Ordinal);
        Assert.Contains("Weir:Admin:MockControl:Targets:a needs both BaseUrl and Token", failure, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/admin")]
    [InlineData("GET", "/admin/nope")]
    [InlineData("GET", "/admin/nope/deeper")]
    [InlineData("POST", "/admin/info")]
    public async Task Unknown_admin_route_with_the_admin_key_returns_404(string method, string path)
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings());
        using var client = ClientWithKey(app, AdminKey);

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_admin_route_without_the_admin_key_returns_401()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings());
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/admin/nope", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer")]
    [InlineData("Bearer wrong-admin-key-0123456789abcdefghijklmnop")]
    [InlineData("Bearer " + AdminKey + "x")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public async Task Admin_without_the_admin_key_returns_401(string? authorization)
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings());
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/admin/info");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public async Task Admin_with_a_tenant_key_returns_401()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var tenantKey = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, Settings());
        using var client = ClientWithKey(app, tenantKey);

        using var models = await client.GetAsync("/v1/models", CancellationToken);
        using var admin = await client.GetAsync("/admin/info", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
        await OpenAiErrorAssert.HasErrorAsync(admin, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Fact]
    public async Task Admin_key_on_v1_returns_401()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        await using var app = new WeirAppFactory(connectionString, Settings());
        using var client = ClientWithKey(app, AdminKey);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Admin_without_a_configured_key_returns_404(string? configured)
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(configured));
        using var client = ClientWithKey(app, AdminKey);

        foreach (var path in new[] { "/admin", "/admin/info", "/admin/requests", "/admin/nope/deeper" })
        {
            using var response = await client.GetAsync(path, CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var post = await client.PostAsync("/admin/info", content: null, CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
    }

    [Theory]
    [InlineData("short-admin-key")]
    [InlineData("0123456789012345678901234567890")] // 31 characters
    [InlineData(" " + AdminKey)]
    [InlineData(AdminKey + "\n")]
    [InlineData("                                        ")]
    public void Admin_key_shorter_than_32_characters_or_padded_fails_at_startup(string configured)
    {
        using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Settings(configured));

        var failure = app.StartupFailure();

        Assert.Contains(nameof(OptionsValidationException), failure, StringComparison.Ordinal);
        Assert.Contains("Weir:Admin:ApiKey", failure, StringComparison.Ordinal);
        if (configured.Trim().Length > 0)
        {
            Assert.DoesNotContain(configured.Trim(), failure, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Admin_is_not_rate_limited_metered_or_logged()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var settings = Settings();
        settings["Weir:IpRateLimit:PermitsPerMinute"] = "1";
        await using var app = new WeirAppFactory(connectionString, settings);
        using var client = app.CreateClient();
        using var requests = new MetricRecorder(app.Services, WeirMetrics.MeterName, "weir.requests");

        // The one permit goes to /v1, the next /v1 request is limited: the bucket is empty.
        using var first = await SendAsync(client, "/v1/models", ApiKeys.Generate().Key);
        using var limited = await SendAsync(client, "/v1/models", ApiKeys.Generate().Key);
        await OpenAiErrorAssert.HasErrorAsync(limited, HttpStatusCode.TooManyRequests, "rate_limit_error", "rate_limited");
        var countedBefore = requests.Measurements.Count;

        for (var i = 0; i < 3; i++)
        {
            using var admitted = await SendAsync(client, "/admin/info", AdminKey);
            Assert.Equal(HttpStatusCode.OK, admitted.StatusCode);
            using var rejected = await SendAsync(client, "/admin/info", "wrong-admin-key-0123456789abcdefghijklmnop");
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        }

        Assert.Equal(countedBefore, requests.Measurements.Count);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.Equal(0, await db.RequestLog.CountAsync(CancellationToken));
        Assert.False((await SendAsync(client, "/admin/info", AdminKey)).Headers.Contains("x-weir-request-id"));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add(TestPeerAddressStartupFilter.Header, Peer);
        return client.SendAsync(request, CancellationToken);
    }

    public static HttpClient ClientWithKey(WeirAppFactory app, string key) => AuthenticationTests.ClientWithKey(app, key);
}
