using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Weir.Gateway.Auth;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// What the gateway's logs carry to the OTLP exporter (SPEC §5.7, CLAUDE.md "Never"): no Weir key or its hash, no
/// provider key, no database password, no prompt or completion text. <see cref="LogExportRecorder"/> renders every
/// exported record whole: formatted message, attributes, scopes and the exception with its stack. Logging runs at
/// <c>Trace</c> for every category, so the check also covers what an operator could turn on while debugging. The paths
/// are the ones that log exceptions or request data: a success, client errors, an upstream error body that echoes the
/// prompt, a non-JSON 2xx, failed settle/log and reserve statements, and an unreachable database.
/// </summary>
public sealed class LogExportAuditTests(PostgresFixture postgres)
{
    private const string PromptMarker = "prompt-marker-7f3a";
    private const string CompletionMarker = "completion-marker-9c1e";
    private const string PasswordMarker = "db-password-marker-51d0";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private static readonly string Request =
        $$"""{"model":"fast","messages":[{"role":"user","content":"{{PromptMarker}}"}]}""";

    private static readonly string Completion =
        $$$"""{"id":"c1","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"{{{CompletionMarker}}}"}}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";

    [Fact]
    public async Task Exported_logs_carry_no_keys_or_content_on_request_and_database_error_paths()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        var recorder = new LogExportRecorder();
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, Completion);
        var secondary = new FakeProvider();
        await using var app = new WeirAppFactory(
            connectionString,
            TraceEverything(TestSettings.Gateway()),
            providers: new Dictionary<string, FakeProvider> { ["primary"] = primary, ["secondary"] = secondary },
            configureServices: recorder.AddTo);
        using var client = await app.CreateReadyClientAsync(CancellationToken);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        await AssertStatusAsync(client, Request, HttpStatusCode.OK);
        await AssertStatusAsync(client, $"{{\"model\":\"fast\",\"messages\":[{{\"content\":\"{PromptMarker}\"", HttpStatusCode.BadRequest);
        using (var stranger = app.CreateClient())
        {
            stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiKeys.Generate().Key);
            await AssertStatusAsync(stranger, Request, HttpStatusCode.Unauthorized);
        }

        // Providers often echo the prompt in an error body; the fallback answers 2xx with a body that isn't JSON.
        primary.RespondWith(HttpStatusCode.InternalServerError, $"{{\"error\":{{\"message\":\"rejected: {PromptMarker}\"}}}}");
        secondary.RespondWith(HttpStatusCode.OK, $"not json: {CompletionMarker}");
        await AssertStatusAsync(client, Request, HttpStatusCode.BadGateway);

        // Settle and its log row fail, then the reserve fails: the Npgsql exceptions are logged whole.
        primary.RespondWith(HttpStatusCode.OK, Completion);
        await ExecuteAsync(connectionString, "ALTER TABLE request_log RENAME TO request_log_gone");
        await AssertStatusAsync(client, Request, HttpStatusCode.OK);
        await ExecuteAsync(connectionString, "ALTER TABLE daily_usage RENAME TO daily_usage_gone");
        await AssertStatusAsync(client, Request, HttpStatusCode.ServiceUnavailable);

        var records = recorder.Records;
        AssertNoSecrets(records, key, "primary-provider-key", "secondary-provider-key", PromptMarker, CompletionMarker);
        // The paths above did log, with their exceptions: the audit isn't vacuous.
        Assert.Contains(records, r => r.Category.EndsWith("ChatCompletionHandler", StringComparison.Ordinal)
            && r.Level == LogLevel.Error && r.Text.Contains("relation \"request_log\" does not exist", StringComparison.Ordinal));
        Assert.Contains(records, r => r.Category.EndsWith("ChatCompletionHandler", StringComparison.Ordinal)
            && r.Level == LogLevel.Error && r.Text.Contains("relation \"daily_usage\" does not exist", StringComparison.Ordinal));
        Assert.Contains(records, r => r.Category.EndsWith("ChatCompletionHandler", StringComparison.Ordinal)
            && r.Text.Contains("isn't a JSON object", StringComparison.Ordinal));
        Assert.Contains(records, r => r.Category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Exported_logs_carry_no_connection_string_when_the_database_rejects_the_login()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var key = await TestTenants.CreateAsync(connectionString, "demo", ["fast"], CancellationToken);
        var wrongPassword = new NpgsqlConnectionStringBuilder(connectionString) { Password = PasswordMarker }.ConnectionString;
        var recorder = new LogExportRecorder();
        await using var app = new WeirAppFactory(
            wrongPassword, TraceEverything(TestSettings.Gateway()), configureServices: recorder.AddTo);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        await AssertStatusAsync(client, Request, HttpStatusCode.ServiceUnavailable);
        using (var ready = await client.GetAsync("/health/ready", CancellationToken))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        }

        var records = recorder.Records;
        AssertNoSecrets(records, key, PasswordMarker, "Password=", PromptMarker);
        Assert.Contains(records, r => r.Category.EndsWith("ApiKeyAuthenticationHandler", StringComparison.Ordinal)
            && r.Text.Contains("28P01", StringComparison.Ordinal));
        Assert.Contains(records, r => r.Category.EndsWith("DatabaseMigrationService", StringComparison.Ordinal)
            && r.Level == LogLevel.Error);
    }

    private static Dictionary<string, string?> TraceEverything(Dictionary<string, string?> settings)
    {
        settings["Logging:LogLevel:Default"] = "Trace";
        return settings;
    }

    private static void AssertNoSecrets(IReadOnlyList<ExportedLog> records, string weirKey, params string[] secrets)
    {
        Assert.NotEmpty(records);
        var hash = ApiKeys.Hash(weirKey);
        string[] all = [weirKey, Convert.ToHexString(hash), Convert.ToBase64String(hash), .. secrets];
        foreach (var secret in all)
        {
            var leak = records.FirstOrDefault(r => r.Text.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.True(leak is null, $"An exported {leak?.Category} log carries a secret:\n{leak?.Text}");
        }
    }

    private static async Task AssertStatusAsync(HttpClient client, string body, HttpStatusCode expected)
    {
        using var response = await client.PostAsync(
            "/v1/chat/completions", new StringContent(body, Encoding.UTF8, "application/json"), CancellationToken);
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}
