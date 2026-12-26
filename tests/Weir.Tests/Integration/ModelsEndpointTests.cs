using System.Net;
using System.Text.Json;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Acceptance criterion 2, the <c>GET /v1/models</c> part (SPEC §5.1, §7).</summary>
public sealed class ModelsEndpointTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Models_lists_only_the_tenants_aliases_that_exist_in_configuration()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["writer", "fast", "retired"], CancellationToken);
        await using var app = new WeirAppFactory(connectionString, TestSettings.Gateway());
        using var client = AuthenticationTests.ClientWithKey(app, key);

        using var response = await client.GetAsync("/v1/models", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("list", body.RootElement.GetProperty("object").GetString());
        var models = body.RootElement.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(["fast", "writer"], models.Select(m => m.GetProperty("id").GetString()));
        Assert.All(models, model =>
        {
            Assert.Equal("model", model.GetProperty("object").GetString());
            Assert.Equal("weir", model.GetProperty("owned_by").GetString());
            // OpenAI's Model object carries `created` (Unix seconds); strict clients expect an integer. Weir has no
            // creation date for an alias, so it is a fixed 0 (SPEC §5.1).
            Assert.Equal(JsonValueKind.Number, model.GetProperty("created").ValueKind);
            Assert.Equal(0L, model.GetProperty("created").GetInt64());
        });
    }
}
