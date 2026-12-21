using System.Net;
using System.Net.Http.Headers;
using Weir.Gateway.Auth;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Acceptance criterion 1 (SPEC §7).</summary>
public sealed class AuthenticationTests(PostgresFixture postgres)
{
    private static readonly Dictionary<string, string?> Aliases = TestSettings.Gateway();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Missing_key_returns_401_invalid_api_key()
    {
        await using var app = new WeirAppFactory(await postgres.CreateMigratedDatabaseAsync(CancellationToken), Aliases);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("Bearer not-a-weir-key")]
    [InlineData("Bearer wr_tooShort")]
    [InlineData("Basic dXNlcjpwYXNz")]
    public async Task Malformed_key_returns_401_invalid_api_key(string authorization)
    {
        await using var app = new WeirAppFactory(await postgres.CreateMigratedDatabaseAsync(CancellationToken), Aliases);
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.TryAddWithoutValidation("Authorization", authorization);

        using var response = await client.SendAsync(request, CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Fact]
    public async Task Unknown_key_returns_401_invalid_api_key()
    {
        await using var app = new WeirAppFactory(await postgres.CreateMigratedDatabaseAsync(CancellationToken), Aliases);
        using var client = ClientWithKey(app, ApiKeys.Generate().Key);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Fact]
    public async Task Inactive_key_returns_401_invalid_api_key()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "inactive", ["fast"], CancellationToken, isActive: false);
        await using var app = new WeirAppFactory(connectionString, Aliases);
        using var client = ClientWithKey(app, key);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("bearer")]
    public async Task Valid_key_is_accepted(string scheme)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, Aliases);
        using var client = app.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.TryAddWithoutValidation("Authorization", $"{scheme} {key}");

        using var response = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Database_unreachable_on_a_cache_miss_returns_503_service_unavailable()
    {
        await using var app = new WeirAppFactory(WeirAppFactory.UnreachableDatabase, Aliases);
        using var client = ClientWithKey(app, ApiKeys.Generate().Key);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(
            response, HttpStatusCode.ServiceUnavailable, "api_error", "service_unavailable");
    }

    internal static HttpClient ClientWithKey(WeirAppFactory app, string key)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }
}
