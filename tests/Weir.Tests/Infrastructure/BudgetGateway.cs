using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;
using Weir.Gateway.Routing;
using Weir.Tests.Integration;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// The gateway against a fresh migrated database with one tenant (<c>demo</c>, aliases <c>fast</c> and <c>writer</c>),
/// fake providers and a fixed clock, plus helpers to read the budget and the usage log: for the budget and fallback
/// tests.
/// </summary>
public sealed class BudgetGateway(
    WeirAppFactory app, HttpClient client, string connectionString, Guid tenantId, string? pooledConnectionString = null)
    : IAsyncDisposable
{
    public const long Limit = 100_000;
    public const string RequestBody = """{"model":"fast","messages":[{"role":"user","content":"hi"}]}""";

    public static readonly DateTimeOffset Now = new(2026, 12, 21, 23, 0, 0, TimeSpan.Zero);
    public static readonly DateOnly Today = new(2026, 12, 21);
    public static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>The shared test routes, with a price for the primary's <c>fast</c> model.</summary>
    public static Dictionary<string, string?> Settings()
    {
        var settings = TestSettings.Gateway();
        settings["Weir:Pricing:0:Provider"] = "primary";
        settings["Weir:Pricing:0:Model"] = "primary-fast-model";
        settings["Weir:Pricing:0:InputPer1M"] = "1";
        settings["Weir:Pricing:0:OutputPer1M"] = "2";
        return settings;
    }

    public static async Task<BudgetGateway> StartAsync(
        PostgresFixture postgres,
        FakeProvider? primary,
        long dailyLimit = Limit,
        Dictionary<string, string?>? settings = null,
        FakeProvider? secondary = null,
        TimeProvider? clock = null,
        int? maxPoolSize = null,
        string[]? aliases = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        // The test databases are unpooled (PostgresFixture). A burst test pools the gateway's own connections instead,
        // so it holds at most maxPoolSize connections however many requests it fires: it must fail on budget logic,
        // never on PostgreSQL's max_connections.
        var appConnectionString = maxPoolSize is { } size
            ? new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true, MaxPoolSize = size }.ConnectionString
            : connectionString;
        var key = await TestTenants.CreateAsync(
            connectionString, "demo", aliases ?? ["fast", "writer"], CancellationToken, dailyTokenLimit: dailyLimit);
        Guid tenantId;
        await using (var db = PostgresFixture.CreateDbContext(connectionString))
        {
            tenantId = await db.Tenants.Where(t => t.Name == "demo").Select(t => t.Id).SingleAsync(CancellationToken);
        }

        var app = new WeirAppFactory(
            appConnectionString,
            settings ?? Settings(),
            clock ?? new FixedDateClock(Now),
            // A null primary keeps the real SocketsHttpHandler, for tests against a loopback server.
            primary is null
                ? new Dictionary<string, FakeProvider> { ["secondary"] = secondary ?? new FakeProvider() }
                : new Dictionary<string, FakeProvider> { ["primary"] = primary, ["secondary"] = secondary ?? new FakeProvider() },
            configureServices);
        return new BudgetGateway(
            app, AuthenticationTests.ClientWithKey(app, key), connectionString, tenantId,
            pooledConnectionString: maxPoolSize is null ? null : appConnectionString);
    }

    public Guid TenantId => tenantId;

    public string ConnectionString => connectionString;

    public IServiceProvider Services => app.Services;

    /// <summary>A client of the same gateway that sends another key, e.g. the admin key.</summary>
    public HttpClient ClientWithKey(string key) => AuthenticationTests.ClientWithKey(app, key);

    public Task<HttpResponseMessage> PostAsync(string body = RequestBody, CancellationToken? cancellationToken = null) =>
        client.PostAsync(
            "/v1/chat/completions",
            new StringContent(body, Encoding.UTF8, "application/json"),
            cancellationToken ?? CancellationToken);

    public Task<HttpResponseMessage> PostAsync(HttpContent content) =>
        client.PostAsync("/v1/chat/completions", content, CancellationToken);

    public Task<HttpResponseMessage> GetAsync(string path) => client.GetAsync(path, CancellationToken);

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => client.SendAsync(request, CancellationToken);

    /// <summary>
    /// A finished request's concurrency slot is freed once its middleware unwinds, a moment after its response and log
    /// row: retry a 503 for a short while instead of racing it.
    /// </summary>
    public async Task<HttpResponseMessage> WaitForNonOverloadedAsync()
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var response = await PostAsync();
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable || deadline.Elapsed > WaitLimit)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(20, CancellationToken);
        }
    }

    /// <summary>The app's own estimate for <paramref name="body"/>.</summary>
    public long Estimate(string body) => EstimateParts(body).Total;

    /// <summary>The app's own estimate for <paramref name="body"/>, as prompt and completion tokens.</summary>
    public TokenEstimate EstimateParts(string body)
    {
        var request = JsonNode.Parse(body)!.AsObject();
        CompletionLimits.ApplyCap(request, app.Services.GetRequiredService<AliasCatalog>().CompletionCap((string)request["model"]!));
        return app.Services.GetRequiredService<TokenEstimator>().Estimate(request);
    }

    public async Task SeedUsageAsync(long used, DateOnly? day = null)
    {
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        db.DailyUsage.Add(new DailyUsage { TenantId = tenantId, Day = day ?? Today, UsedTokens = used, ReservedTokens = 0 });
        await db.SaveChangesAsync(CancellationToken);
    }

    public async Task<(long Used, long Reserved)> UsageAsync(DateOnly? day = null) =>
        await FindUsageAsync(day) ?? throw new InvalidOperationException($"No usage row for {day ?? Today}.");

    public async Task<(long Used, long Reserved)?> FindUsageAsync(DateOnly? day = null)
    {
        var on = day ?? Today;
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        var row = await db.DailyUsage.AsNoTracking()
            .SingleOrDefaultAsync(u => u.TenantId == tenantId && u.Day == on, CancellationToken);
        return row is null ? null : (row.UsedTokens, row.ReservedTokens);
    }

    public async Task<List<RequestLog>> LogRowsAsync()
    {
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        return await db.RequestLog.AsNoTracking().ToListAsync(CancellationToken);
    }

    /// <summary>For requests whose client left: the server finishes on its own after the client gave up.</summary>
    public async Task<RequestLog> WaitForLogRowAsync()
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            var rows = await LogRowsAsync();
            if (rows.Count > 0 || deadline.Elapsed > WaitLimit)
            {
                return Assert.Single(rows);
            }

            await Task.Delay(50, CancellationToken);
        }
    }

    public async Task WaitUntilAStatementWaitsForALockAsync(int statements = 1)
    {
        await using var connection = await OpenConnectionAsync();
        await using var waiting = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'",
            connection);
        var deadline = Stopwatch.StartNew();
        while ((long)(await waiting.ExecuteScalarAsync(CancellationToken))! < statements)
        {
            Assert.True(deadline.Elapsed < WaitLimit, "No statement started waiting for the lock.");
            await Task.Delay(20, CancellationToken);
        }
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    public async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
        if (pooledConnectionString is not null)
        {
            // Idle pooled connections would otherwise stay open after the test.
            await using var connection = new NpgsqlConnection(pooledConnectionString);
            NpgsqlConnection.ClearPool(connection);
        }
    }
}
