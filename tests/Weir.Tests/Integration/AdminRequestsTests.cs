using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>Console criteria C4–C6 (SPEC §14.4, §14.9): <c>GET /admin/requests</c>.</summary>
public sealed class AdminRequestsTests(PostgresFixture postgres)
{
    private const string AdminKey = AdminAuthenticationTests.AdminKey;

    private const string TraceA = "4bf92f3577b34da6a3ce929d0e0e4736";

    private const string TraceB = "0af7651916cd43dd8448eb211c80319c";

    private static readonly DateTimeOffset Start = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_requests_returns_rows_newest_first_with_the_tenant_name()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var first = await env.SeedAsync(env.Alpha, errorCode: null);
        var second = await env.SeedAsync(env.Beta, errorCode: "budget_exceeded", status: 429);
        var third = await env.SeedAsync(env.Alpha, errorCode: null);

        var page = await env.GetPageAsync("/admin/requests");

        Assert.Equal([third, second, first], page.Ids);
        Assert.Equal(["alpha", "beta", "alpha"], page.Items.Select(i => i.GetProperty("tenantName").GetString()));
        Assert.Null(page.NextBefore);
    }

    [Fact]
    public async Task Admin_requests_filters_by_tenant()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var a1 = await env.SeedAsync(env.Alpha, errorCode: null);
        await env.SeedAsync(env.Beta, errorCode: null);
        var a2 = await env.SeedAsync(env.Alpha, errorCode: "upstream_unavailable", status: 502);

        var alpha = await env.GetPageAsync($"/admin/requests?tenantId={env.Alpha}");
        var unknown = await env.GetPageAsync($"/admin/requests?tenantId={Guid.NewGuid()}");

        Assert.Equal([a2, a1], alpha.Ids);
        Assert.Empty(unknown.Ids);
    }

    [Theory]
    [InlineData("ok", new[] { 0, 3 })]
    [InlineData("error", new[] { 1, 2, 4 })]
    [InlineData("budget_exceeded", new[] { 1, 4 })]
    [InlineData("client_disconnected", new[] { 2 })]
    [InlineData("upstream_client_error", new int[0])]
    public async Task Admin_requests_filters_by_outcome(string outcome, int[] expectedSeedIndexes)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var ids = new List<long>
        {
            await env.SeedAsync(env.Alpha, errorCode: null),
            await env.SeedAsync(env.Alpha, errorCode: "budget_exceeded", status: 429),
            await env.SeedAsync(env.Beta, errorCode: "client_disconnected", status: 499),
            await env.SeedAsync(env.Beta, errorCode: null),
            await env.SeedAsync(env.Beta, errorCode: "budget_exceeded", status: 429),
        };

        var page = await env.GetPageAsync($"/admin/requests?outcome={outcome}");

        Assert.Equal(expectedSeedIndexes.Select(i => ids[i]).OrderDescending(), page.Ids);
    }

    [Fact]
    public async Task Admin_requests_outcome_filter_finds_every_error_code_the_gateway_can_produce()
    {
        // ErrorCode is the only type the gateway's errors and log rows accept, so ErrorCode.All is every code it can
        // write: each must be a valid filter that finds its own row and no other.
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedAsync(env.Alpha, errorCode: null);
        var seeded = new Dictionary<string, long>();
        foreach (var code in ErrorCode.All)
        {
            seeded[code.Value] = await env.SeedAsync(env.Alpha, code.Value, status: 400);
        }

        foreach (var (code, id) in seeded)
        {
            var page = await env.GetPageAsync($"/admin/requests?outcome={code}");
            Assert.Equal([id], page.Ids);
        }
    }

    [Fact]
    public async Task Admin_requests_combines_tenant_and_outcome_filters()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedAsync(env.Alpha, errorCode: null);
        var alphaError = await env.SeedAsync(env.Alpha, errorCode: "rate_limited", status: 429);
        await env.SeedAsync(env.Beta, errorCode: "rate_limited", status: 429);

        var page = await env.GetPageAsync($"/admin/requests?tenantId={env.Alpha}&outcome=error");

        Assert.Equal([alphaError], page.Ids);
    }

    [Theory]
    [InlineData(5, 2)]
    [InlineData(4, 2)]
    [InlineData(3, 1)]
    [InlineData(2, 200)]
    public async Task Admin_requests_paging_with_before_returns_every_row_exactly_once(int rowCount, int limit)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var seeded = new List<long>();
        for (var i = 0; i < rowCount; i++)
        {
            seeded.Add(await env.SeedAsync(i % 2 == 0 ? env.Alpha : env.Beta, errorCode: null));
        }

        var seen = new List<long>();
        var pages = 0;
        string? path = $"/admin/requests?limit={limit}";
        while (path is not null)
        {
            var page = await env.GetPageAsync(path);
            pages++;
            Assert.InRange(page.Ids.Count, 1, limit);
            seen.AddRange(page.Ids);
            path = page.NextBefore is { } before ? $"/admin/requests?limit={limit}&before={before}" : null;
            Assert.True(pages <= rowCount, "Paging did not end.");
        }

        Assert.Equal(seeded.OrderDescending(), seen);
        Assert.Equal((rowCount + limit - 1) / limit, pages);
    }

    [Fact]
    public async Task Admin_requests_pages_within_a_tenant_filter()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var alpha = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            alpha.Add(await env.SeedAsync(env.Alpha, errorCode: null));
            await env.SeedAsync(env.Beta, errorCode: null);
        }

        var first = await env.GetPageAsync($"/admin/requests?tenantId={env.Alpha}&limit=2");
        var second = await env.GetPageAsync($"/admin/requests?tenantId={env.Alpha}&limit=2&before={first.NextBefore}");

        Assert.Equal([alpha[2], alpha[1]], first.Ids);
        Assert.Equal(alpha[1], first.NextBefore);
        Assert.Equal([alpha[0]], second.Ids);
        Assert.Null(second.NextBefore);
    }

    [Fact]
    public async Task Admin_requests_returns_50_rows_by_default()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedManyAsync(env.Alpha, 51);

        var page = await env.GetPageAsync("/admin/requests");

        Assert.Equal(50, page.Ids.Count);
        Assert.Equal(page.Ids[^1], page.NextBefore);
    }

    [Fact]
    public async Task Admin_requests_returns_200_rows_at_the_maximum_limit()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedManyAsync(env.Alpha, 201);

        var first = await env.GetPageAsync("/admin/requests?limit=200");
        var second = await env.GetPageAsync($"/admin/requests?limit=200&before={first.NextBefore}");

        Assert.Equal(200, first.Ids.Count);
        Assert.Equal(first.Ids[^1], first.NextBefore);
        Assert.Single(second.Ids);
        Assert.Null(second.NextBefore);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-admin-key-0123456789abcdefghijklmnop")]
    [InlineData("tenant")]
    public async Task Admin_requests_without_the_admin_key_returns_401(string? key)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedAsync(env.Alpha, errorCode: null);
        using var client = env.ClientWithKey(key == "tenant" ? env.AlphaKey : key);

        using var response = await client.GetAsync("/admin/requests", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.Unauthorized, "authentication_error", "invalid_api_key");
    }

    [Theory]
    [InlineData("outcome=bogus")]
    [InlineData("outcome=OK")]
    [InlineData("outcome=")]
    [InlineData("tenantId=not-a-uuid")]
    [InlineData("tenantId=")]
    [InlineData("limit=0")]
    [InlineData("limit=201")]
    [InlineData("limit=-1")]
    [InlineData("limit=abc")]
    [InlineData("limit=1.5")]
    [InlineData("limit=%2B5")]
    [InlineData("limit=99999999999")]
    [InlineData("limit=1&limit=2")]
    [InlineData("before=0")]
    [InlineData("before=-5")]
    [InlineData("before=abc")]
    [InlineData("outcome=ok&outcome=error")]
    public async Task Admin_requests_rejects_an_invalid_query(string query)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);

        using var response = await env.Admin.GetAsync($"/admin/requests?{query}", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
    }

    [Theory]
    [InlineData(TraceA)]
    [InlineData("not-a-trace-id")]
    public async Task Admin_requests_trace_search_without_a_tenant_returns_400(string traceId)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        await env.SeedAsync(env.Alpha, errorCode: null, traceId: TraceA);

        using var response = await env.Admin.GetAsync($"/admin/requests?traceId={traceId}", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
    }

    [Theory]
    [InlineData("4BF92F3577B34DA6A3CE929D0E0E4736")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e473")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e47360")]
    [InlineData("4bf92f3577b34da6a3ce929d0e0e473g")]
    [InlineData("")]
    public async Task Admin_requests_malformed_trace_id_returns_400(string traceId)
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);

        using var response = await env.Admin.GetAsync(
            $"/admin/requests?tenantId={env.Alpha}&traceId={traceId}", CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
    }

    [Fact]
    public async Task Admin_requests_trace_search_is_scoped_to_the_tenant()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var alphaRow = await env.SeedAsync(env.Alpha, errorCode: null, traceId: TraceA);
        await env.SeedAsync(env.Alpha, errorCode: null, traceId: TraceB);
        await env.SeedAsync(env.Beta, errorCode: null, traceId: TraceB);

        var own = await env.GetPageAsync($"/admin/requests?tenantId={env.Alpha}&traceId={TraceA}");
        var other = await env.GetPageAsync($"/admin/requests?tenantId={env.Beta}&traceId={TraceA}");

        Assert.Equal([alphaRow], own.Ids);
        Assert.Equal(TraceA, Assert.Single(own.Items).GetProperty("traceId").GetString());
        Assert.Empty(other.Ids);
    }

    [Fact]
    public async Task Admin_requests_row_has_exactly_the_specified_fields()
    {
        await using var env = await AdminEnvironment.StartAsync(postgres);
        var id = await env.SeedAsync(env.Alpha, errorCode: null, traceId: TraceA);

        using var response = await env.Admin.GetAsync("/admin/requests", CancellationToken);
        var json = await response.Content.ReadAsStringAsync(CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(json);
        Assert.Equal(["items", "nextBefore"], body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(
            new[]
            {
                "alias", "attempts", "completionTokens", "costUsd", "createdAt", "errorCode", "estimatedTokens",
                "fallbackUsed", "id", "latencyMs", "model", "promptTokens", "provider", "statusCode", "tenantId",
                "tenantName", "traceId", "usageEstimated",
            },
            row.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

        Assert.Equal(id, row.GetProperty("id").GetInt64());
        Assert.Equal(Start, row.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(env.Alpha, row.GetProperty("tenantId").GetGuid());
        Assert.Equal("alpha", row.GetProperty("tenantName").GetString());
        Assert.Equal("fast", row.GetProperty("alias").GetString());
        Assert.Equal("primary", row.GetProperty("provider").GetString());
        Assert.Equal("primary-fast-model", row.GetProperty("model").GetString());
        Assert.Equal(200, row.GetProperty("statusCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("errorCode").ValueKind);
        Assert.Equal(10, row.GetProperty("promptTokens").GetInt64());
        Assert.Equal(5, row.GetProperty("completionTokens").GetInt64());
        Assert.Equal(600, row.GetProperty("estimatedTokens").GetInt64());
        Assert.False(row.GetProperty("usageEstimated").GetBoolean());
        Assert.Equal(0.000020m, row.GetProperty("costUsd").GetDecimal());
        Assert.Equal(123, row.GetProperty("latencyMs").GetInt32());
        Assert.Equal(2, row.GetProperty("attempts").GetInt32());
        Assert.True(row.GetProperty("fallbackUsed").GetBoolean());
        Assert.Equal(TraceA, row.GetProperty("traceId").GetString());

        // Nothing that identifies a key: not the key, its display prefix or its hash.
        await using var db = PostgresFixture.CreateDbContext(env.ConnectionString);
        var tenant = await db.Tenants.SingleAsync(t => t.Id == env.Alpha, CancellationToken);
        Assert.DoesNotContain(env.AlphaKey, json, StringComparison.Ordinal);
        Assert.DoesNotContain(tenant.KeyPrefix, json, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(tenant.KeyHash), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToBase64String(tenant.KeyHash), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_requests_finds_a_chat_completion_by_its_request_id()
    {
        await using var gateway = await BudgetGateway.StartAsync(
            postgres,
            new FakeProvider().RespondWith(
                HttpStatusCode.OK,
                """{"id":"c","object":"chat.completion","choices":[],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}"""),
            settings: WithAdminKey(BudgetGateway.Settings()));
        using var admin = gateway.ClientWithKey(AdminKey);

        using var completion = await gateway.PostAsync();
        var requestId = completion.Headers.GetValues(RequestId.HeaderName).Single();
        using var response = await admin.GetAsync(
            $"/admin/requests?tenantId={gateway.TenantId}&traceId={requestId}", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, completion.StatusCode);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var row = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(requestId, row.GetProperty("traceId").GetString());
        Assert.Equal("demo", row.GetProperty("tenantName").GetString());
        Assert.Equal(10, row.GetProperty("promptTokens").GetInt64());
        Assert.Equal(5, row.GetProperty("completionTokens").GetInt64());
        Assert.Equal(0.00002m, row.GetProperty("costUsd").GetDecimal());
        // Reading the log is not itself logged.
        Assert.Single(await gateway.LogRowsAsync());
    }

    private static Dictionary<string, string?> WithAdminKey(Dictionary<string, string?> settings)
    {
        settings["Weir:Admin:ApiKey"] = AdminKey;
        return settings;
    }

    private sealed record Page(IReadOnlyList<JsonElement> Items, long? NextBefore)
    {
        public List<long> Ids => [.. Items.Select(i => i.GetProperty("id").GetInt64())];
    }

    /// <summary>Two tenants, <c>alpha</c> and <c>beta</c>, and a gateway with the admin key set.</summary>
    private sealed class AdminEnvironment(
        WeirAppFactory app, HttpClient admin, string connectionString, Guid alpha, Guid beta, string alphaKey)
        : IAsyncDisposable
    {
        private int _seeded;

        public HttpClient Admin => admin;

        /// <summary>A client of the same gateway with another key, or with none.</summary>
        public HttpClient ClientWithKey(string? key) =>
            key is null ? app.CreateClient() : AdminAuthenticationTests.ClientWithKey(app, key);

        public string ConnectionString => connectionString;

        public Guid Alpha => alpha;

        public Guid Beta => beta;

        public string AlphaKey => alphaKey;

        public static async Task<AdminEnvironment> StartAsync(PostgresFixture postgres)
        {
            var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
            var alphaKey = await TestTenants.CreateAsync(connectionString, "alpha", ["fast"], CancellationToken);
            await TestTenants.CreateAsync(connectionString, "beta", ["fast"], CancellationToken);
            Guid alpha, beta;
            await using (var db = PostgresFixture.CreateDbContext(connectionString))
            {
                alpha = await db.Tenants.Where(t => t.Name == "alpha").Select(t => t.Id).SingleAsync(CancellationToken);
                beta = await db.Tenants.Where(t => t.Name == "beta").Select(t => t.Id).SingleAsync(CancellationToken);
            }

            var app = new WeirAppFactory(connectionString, AdminAuthenticationTests.Settings());
            var client = AdminAuthenticationTests.ClientWithKey(app, AdminKey);
            return new AdminEnvironment(app, client, connectionString, alpha, beta, alphaKey);
        }

        public async Task<long> SeedAsync(Guid tenantId, string? errorCode, int status = 200, string? traceId = null)
        {
            await using var db = PostgresFixture.CreateDbContext(connectionString);
            var row = NewRow(tenantId, errorCode, status, traceId);
            db.RequestLog.Add(row);
            await db.SaveChangesAsync(CancellationToken);
            return row.Id;
        }

        public async Task SeedManyAsync(Guid tenantId, int count)
        {
            await using var db = PostgresFixture.CreateDbContext(connectionString);
            for (var i = 0; i < count; i++)
            {
                db.RequestLog.Add(NewRow(tenantId, errorCode: null, status: 200, traceId: null));
            }

            await db.SaveChangesAsync(CancellationToken);
        }

        public async Task<Page> GetPageAsync(string path)
        {
            using var response = await admin.GetAsync(path, CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
            var items = body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
            var next = body.RootElement.GetProperty("nextBefore");
            return new Page(items, next.ValueKind == JsonValueKind.Null ? null : next.GetInt64());
        }

        private RequestLog NewRow(Guid tenantId, string? errorCode, int status, string? traceId) => new()
        {
            TenantId = tenantId,
            Alias = "fast",
            Provider = "primary",
            Model = "primary-fast-model",
            StatusCode = status,
            ErrorCode = errorCode,
            PromptTokens = 10,
            CompletionTokens = 5,
            EstimatedTokens = 600,
            UsageEstimated = false,
            CostUsd = 0.000020m,
            LatencyMs = 123,
            Attempts = 2,
            FallbackUsed = true,
            // Created in id order, but the page is ordered by id alone.
            CreatedAt = Start.AddSeconds(Interlocked.Increment(ref _seeded) - 1),
            TraceId = traceId,
        };

        public async ValueTask DisposeAsync()
        {
            admin.Dispose();
            await app.DisposeAsync();
        }
    }
}
