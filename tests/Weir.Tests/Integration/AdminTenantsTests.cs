using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Weir.Gateway.Data;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Console criterion C7 (SPEC §14.4, §14.9): <c>GET /admin/tenants</c>.</summary>
public sealed class AdminTenantsTests(PostgresFixture postgres)
{
    private const string AdminKey = AdminAuthenticationTests.AdminKey;

    private const string ChatCompletion =
        """{"id":"c","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_tenants_shows_todays_used_reserved_and_remaining_including_inactive_tenants()
    {
        await using var gateway = await StartAsync();
        var inactive = await AddTenantAsync(gateway, "zeta", isActive: false, dailyTokenLimit: 5_000);
        await SeedUsageAsync(gateway, gateway.TenantId, BudgetGateway.Today, used: 30_000, reserved: 20_000);
        await SeedUsageAsync(gateway, gateway.TenantId, BudgetGateway.Today.AddDays(-1), used: 99_000, reserved: 0);

        var items = await GetTenantsAsync(gateway);

        Assert.Equal(["demo", "zeta"], items.Select(i => i.GetProperty("name").GetString()));
        var demo = items[0];
        Assert.Equal(gateway.TenantId, demo.GetProperty("id").GetGuid());
        Assert.True(demo.GetProperty("isActive").GetBoolean());
        Assert.Equal("2026-12-21", demo.GetProperty("day").GetString());
        Assert.Equal(BudgetGateway.Limit, demo.GetProperty("dailyTokenLimit").GetInt64());
        Assert.Equal(30_000, demo.GetProperty("usedTokens").GetInt64());
        Assert.Equal(20_000, demo.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(50_000, demo.GetProperty("remainingTokens").GetInt64());

        var zeta = items[1];
        Assert.Equal(inactive, zeta.GetProperty("id").GetGuid());
        Assert.False(zeta.GetProperty("isActive").GetBoolean());
        Assert.Equal(0, zeta.GetProperty("usedTokens").GetInt64());
        Assert.Equal(0, zeta.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(5_000, zeta.GetProperty("remainingTokens").GetInt64());
    }

    [Fact]
    public async Task Admin_tenants_after_utc_midnight_shows_yesterdays_usage_as_0()
    {
        var clock = new FakeTimeProvider(BudgetGateway.Now); // 23:00 UTC
        await using var gateway = await StartAsync(clock: clock);
        await SeedUsageAsync(gateway, gateway.TenantId, BudgetGateway.Today, used: 40_000, reserved: 1_000);

        var before = Assert.Single(await GetTenantsAsync(gateway));
        clock.Advance(TimeSpan.FromHours(1));
        var after = Assert.Single(await GetTenantsAsync(gateway));

        Assert.Equal("2026-12-21", before.GetProperty("day").GetString());
        Assert.Equal(40_000, before.GetProperty("usedTokens").GetInt64());
        Assert.Equal(59_000, before.GetProperty("remainingTokens").GetInt64());
        Assert.Equal("2026-12-22", after.GetProperty("day").GetString());
        Assert.Equal(0, after.GetProperty("usedTokens").GetInt64());
        Assert.Equal(0, after.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(BudgetGateway.Limit, after.GetProperty("remainingTokens").GetInt64());
    }

    [Fact]
    public async Task Admin_tenants_remaining_matches_the_budget_header_after_a_chat_completion()
    {
        await using var gateway = await StartAsync(new FakeProvider().RespondWith(HttpStatusCode.OK, ChatCompletion));

        using var completion = await gateway.PostAsync();
        var header = long.Parse(completion.Headers.GetValues("x-weir-budget-remaining").Single(), CultureInfo.InvariantCulture);
        var demo = Assert.Single(await GetTenantsAsync(gateway));

        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        Assert.Equal(15, demo.GetProperty("usedTokens").GetInt64());
        Assert.Equal(0, demo.GetProperty("reservedTokens").GetInt64());
        Assert.Equal(header, demo.GetProperty("remainingTokens").GetInt64());
        // Reading tenants is not itself logged.
        Assert.Single(await gateway.LogRowsAsync());
    }

    [Fact]
    public async Task Admin_tenants_row_has_exactly_the_specified_fields()
    {
        await using var gateway = await StartAsync();
        using var admin = gateway.ClientWithKey(AdminKey);

        using var response = await admin.GetAsync("/admin/tenants", CancellationToken);
        var json = await response.Content.ReadAsStringAsync(CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(json);
        Assert.Equal(["items"], body.RootElement.EnumerateObject().Select(p => p.Name));
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(
            new[]
            {
                "allowedAliases", "dailyTokenLimit", "day", "id", "isActive", "keyPrefix", "name", "remainingTokens",
                "reservedTokens", "rpmLimit", "usedTokens",
            },
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        await using var db = PostgresFixture.CreateDbContext(gateway.ConnectionString);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == gateway.TenantId, CancellationToken);
        Assert.Equal(tenant.KeyPrefix, row.GetProperty("keyPrefix").GetString());
        Assert.Equal(tenant.RpmLimit, row.GetProperty("rpmLimit").GetInt32());
        Assert.Equal(["fast", "writer"], row.GetProperty("allowedAliases").EnumerateArray().Select(a => a.GetString()));
        // The display prefix only: never the key hash.
        Assert.DoesNotContain(Convert.ToHexString(tenant.KeyHash), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(tenant.KeyHash), json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("wrong")]
    [InlineData("tenant")]
    public async Task Admin_tenants_without_the_admin_key_returns_401(string key)
    {
        await using var gateway = await StartAsync();
        using var client = gateway.ClientWithKey("wrong-admin-key-0123456789abcdefghijklmnop");
        if (key == "none")
        {
            client.DefaultRequestHeaders.Authorization = null;
        }

        // The gateway's own client carries the tenant's key.
        using var response = key == "tenant"
            ? await gateway.GetAsync("/admin/tenants")
            : await client.GetAsync("/admin/tenants", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    private Task<BudgetGateway> StartAsync(FakeProvider? primary = null, TimeProvider? clock = null)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:Admin:ApiKey"] = AdminKey;
        return BudgetGateway.StartAsync(postgres, primary ?? new FakeProvider(), settings: settings, clock: clock);
    }

    private static async Task<Guid> AddTenantAsync(BudgetGateway gateway, string name, bool isActive, long dailyTokenLimit)
    {
        await TestTenants.CreateAsync(
            gateway.ConnectionString, name, ["fast"], CancellationToken, isActive: isActive, dailyTokenLimit: dailyTokenLimit);
        await using var db = PostgresFixture.CreateDbContext(gateway.ConnectionString);
        return await db.Tenants.Where(t => t.Name == name).Select(t => t.Id).SingleAsync(CancellationToken);
    }

    private static async Task SeedUsageAsync(BudgetGateway gateway, Guid tenantId, DateOnly day, long used, long reserved)
    {
        await using var db = PostgresFixture.CreateDbContext(gateway.ConnectionString);
        db.DailyUsage.Add(new DailyUsage { TenantId = tenantId, Day = day, UsedTokens = used, ReservedTokens = reserved });
        await db.SaveChangesAsync(CancellationToken);
    }

    private static async Task<List<JsonElement>> GetTenantsAsync(BudgetGateway gateway)
    {
        using var admin = gateway.ClientWithKey(AdminKey);
        using var response = await admin.GetAsync("/admin/tenants", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        return [.. body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone())];
    }
}
