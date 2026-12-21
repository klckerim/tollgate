using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Acceptance criterion 16: the per-tenant RPM limit (SPEC §5.3, §7).</summary>
public sealed class RateLimitTests(PostgresFixture postgres)
{
    private const string RequestBody = """{"model":"fast","messages":[{"role":"user","content":"hi"}]}""";
    private const string CompletionBody = """
        {"id":"chatcmpl-1","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rpm_exceeded_returns_429_rate_limited_with_retry_after()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, rpmLimit: 2);
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, CompletionBody);
        await using var app = new WeirAppFactory(
            connectionString, TestSettings.Gateway(), providers: new Dictionary<string, FakeProvider> { ["primary"] = primary });
        using var client = AuthenticationTests.ClientWithKey(app, key);

        using var first = await PostAsync(client);
        using var second = await PostAsync(client);
        using var third = await PostAsync(client);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await OpenAiErrorAssert.HasErrorAsync(third, HttpStatusCode.TooManyRequests, "rate_limit_error", "rate_limited");
        var retryAfter = third.Headers.RetryAfter?.Delta;
        Assert.NotNull(retryAfter);
        Assert.InRange(retryAfter.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(2, primary.Requests.Count);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.Equal(2, await db.RequestLog.CountAsync(CancellationToken));
    }

    [Fact]
    public async Task Models_requests_count_against_the_tenant_rpm()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, rpmLimit: 2);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var client = AuthenticationTests.ClientWithKey(app, key);

        using var first = await client.GetAsync("/v1/models", CancellationToken);
        using var second = await client.GetAsync("/v1/models", CancellationToken);
        using var third = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await OpenAiErrorAssert.HasErrorAsync(third, HttpStatusCode.TooManyRequests, "rate_limit_error", "rate_limited");
        Assert.NotNull(third.Headers.RetryAfter);
    }

    [Fact]
    public async Task Tenants_have_separate_rpm_buckets()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var busyKey = await TestTenants.CreateAsync(connectionString, "busy", ["fast"], CancellationToken, rpmLimit: 1);
        var quietKey = await TestTenants.CreateAsync(connectionString, "quiet", ["fast"], CancellationToken, rpmLimit: 1);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var busy = AuthenticationTests.ClientWithKey(app, busyKey);
        using var quiet = AuthenticationTests.ClientWithKey(app, quietKey);

        using var busyFirst = await busy.GetAsync("/v1/models", CancellationToken);
        using var busySecond = await busy.GetAsync("/v1/models", CancellationToken);
        using var quietFirst = await quiet.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, busyFirst.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, busySecond.StatusCode);
        Assert.Equal(HttpStatusCode.OK, quietFirst.StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_are_not_rate_limited()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken, rpmLimit: 1);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var waitForReady = await app.CreateReadyClientAsync(CancellationToken);
        // The key authenticates the probe too, so only the path keeps it out of the tenant's bucket.
        using var client = AuthenticationTests.ClientWithKey(app, key);

        for (var i = 0; i < 5; i++)
        {
            using var live = await client.GetAsync("/health/live", CancellationToken);
            using var ready = await client.GetAsync("/health/ready", CancellationToken);
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        using var models = await client.GetAsync("/v1/models", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, models.StatusCode);
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client) =>
        client.PostAsync(
            "/v1/chat/completions", new StringContent(RequestBody, Encoding.UTF8, "application/json"), CancellationToken);
}
