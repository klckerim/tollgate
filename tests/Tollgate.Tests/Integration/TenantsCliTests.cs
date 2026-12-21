using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Cli;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Integration;

public sealed class TenantsCliTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Create_stores_the_key_hash_and_prints_the_key_once_to_stdout()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);

        var result = await RunAsync(
            connectionString, "tenants", "create", "--name", "demo", "--daily-limit", "200000", "--rpm", "60", "--aliases", "fast,writer");

        Assert.Equal(TenantsCli.Success, result.ExitCode);
        var key = Assert.Single(result.OutputLines);
        Assert.Matches("^tg_[A-Za-z0-9_-]{32}$", key);
        Assert.DoesNotContain(key, result.Error, StringComparison.Ordinal);

        await using var db = PostgresFixture.CreateDbContext(connectionString);
        var tenant = await db.Tenants.SingleAsync(CancellationToken);
        Assert.Equal("demo", tenant.Name);
        Assert.Equal(ApiKeys.Hash(key), tenant.KeyHash);
        Assert.Equal(key[..8], tenant.KeyPrefix);
        Assert.Equal(200_000, tenant.DailyTokenLimit);
        Assert.Equal(60, tenant.RpmLimit);
        Assert.Equal(["fast", "writer"], tenant.AllowedAliases);
        Assert.True(tenant.IsActive);
        Assert.Equal(Now, tenant.CreatedAt);
    }

    [Fact]
    public async Task Create_rejects_aliases_that_are_not_configured_without_touching_the_database()
    {
        var result = await RunAsync(
            TollgateAppFactory.UnreachableDatabase,
            "tenants", "create", "--name", "demo", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast,typo");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("Unknown alias(es): typo", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Cannot reach", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.OutputLines);
    }

    [Fact]
    public async Task Create_rejects_a_duplicate_name()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        string[] create = ["tenants", "create", "--name", "demo", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast"];
        Assert.Equal(TenantsCli.Success, (await RunAsync(connectionString, create)).ExitCode);

        var result = await RunAsync(connectionString, create);

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("already exists", result.Error, StringComparison.Ordinal);
        Assert.Empty(result.OutputLines);
    }

    [Theory]
    [InlineData("--daily-limit", "1000", "--rpm", "10", "--aliases", "fast")]
    [InlineData("--name", "demo", "--daily-limit", "0", "--rpm", "10", "--aliases", "fast")]
    [InlineData("--name", "demo", "--daily-limit", "1000", "--rpm", "-5", "--aliases", "fast")]
    [InlineData("--name", "demo", "--daily-limit", "lots", "--rpm", "10", "--aliases", "fast")]
    [InlineData("--name", "demo", "--daily-limit", "1000", "--rpm", "10", "--aliases", " , ")]
    [InlineData("--name", "demo", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast", "--color", "red")]
    [InlineData("--name", "demo", "--name", "other", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast")]
    [InlineData("--name", "red\u001b[31m", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast")]
    [InlineData("--name")]
    public async Task Create_rejects_invalid_arguments_without_touching_the_database(params string[] options)
    {
        var result = await RunAsync(TollgateAppFactory.UnreachableDatabase, ["tenants", "create", .. options]);

        Assert.Equal(TenantsCli.InvalidArguments, result.ExitCode);
        Assert.Contains("Usage:", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Cannot reach", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deactivate_marks_the_tenant_inactive()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var created = await RunAsync(
            connectionString, "tenants", "create", "--name", "demo", "--daily-limit", "1000", "--rpm", "10", "--aliases", "fast");
        Assert.Equal(TenantsCli.Success, created.ExitCode);

        var result = await RunAsync(connectionString, "tenants", "deactivate", "--name", "demo");

        Assert.Equal(TenantsCli.Success, result.ExitCode);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.False((await db.Tenants.SingleAsync(CancellationToken)).IsActive);
    }

    [Fact]
    public async Task Deactivate_fails_for_an_unknown_tenant()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);

        var result = await RunAsync(connectionString, "tenants", "deactivate", "--name", "ghost");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("ghost", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_shows_tenants_with_key_prefixes_only()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var created = await RunAsync(
            connectionString, "tenants", "create", "--name", "demo", "--daily-limit", "200000", "--rpm", "60", "--aliases", "fast");
        var key = Assert.Single(created.OutputLines);
        Assert.Equal(TenantsCli.Success, (await RunAsync(connectionString, "tenants", "deactivate", "--name", "demo")).ExitCode);

        var result = await RunAsync(connectionString, "tenants", "list");

        Assert.Equal(TenantsCli.Success, result.ExitCode);
        Assert.Equal(2, result.OutputLines.Count);
        Assert.Equal(
            ["demo", key[..8] + "…", "200000", "60", "fast", "no", "2026-12-21", "10:30"],
            result.OutputLines[1].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain(key, result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_fail_with_a_clear_error_and_do_not_migrate_when_the_schema_is_missing()
    {
        var connectionString = await postgres.CreateEmptyDatabaseAsync(CancellationToken);

        var result = await RunAsync(connectionString, "tenants", "list");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("pending migration", result.Error, StringComparison.Ordinal);
        await using var db = PostgresFixture.CreateDbContext(connectionString);
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(CancellationToken));
    }

    [Fact]
    public async Task Commands_fail_with_a_clear_error_when_the_database_is_unreachable()
    {
        var result = await RunAsync(TollgateAppFactory.UnreachableDatabase, "tenants", "list");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("Cannot reach the database", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Password", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Commands_fail_with_a_one_line_error_when_the_password_is_wrong()
    {
        var connectionString = await postgres.CreateMigratedDatabaseAsync(CancellationToken);
        var wrongPassword = new NpgsqlConnectionStringBuilder(connectionString) { Password = "wrong-password" }.ConnectionString;

        var result = await RunAsync(wrongPassword, "tenants", "list");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("password authentication failed", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-password", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Commands_fail_without_a_connection_string()
    {
        var result = await RunAsync(connectionString: null, "tenants", "list");

        Assert.Equal(TenantsCli.Failure, result.ExitCode);
        Assert.Contains("ConnectionStrings:tollgate", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("tenants")]
    [InlineData("tenants", "rename", "--name", "demo")]
    [InlineData("tenants", "list", "--name", "demo")]
    public async Task Unknown_commands_print_usage(params string[] args)
    {
        var result = await RunAsync(TollgateAppFactory.UnreachableDatabase, args);

        Assert.Equal(TenantsCli.InvalidArguments, result.ExitCode);
        Assert.Contains("Usage:", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "tenants", "list")]
    [InlineData(true, "tenants")]
    [InlineData(false)]
    [InlineData(false, "--urls", "http://localhost:5000")]
    [InlineData(false, "list", "tenants")]
    public void Only_a_leading_tenants_argument_runs_the_cli(bool expected, params string[] args) =>
        Assert.Equal(expected, TenantsCli.IsInvocation(args));

    private static async Task<CliResult> RunAsync(string? connectionString, params string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:tollgate"] = connectionString,
                ["Tollgate:Aliases:fast:0:Provider"] = "primary",
                ["Tollgate:Aliases:writer:0:Provider"] = "primary",
            })
            .Build();
        await using var output = new StringWriter();
        await using var error = new StringWriter();

        var exitCode = await TenantsCli.RunAsync(args, configuration, output, error, new FakeTimeProvider(Now), CancellationToken);

        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    private sealed record CliResult(int ExitCode, string Output, string Error)
    {
        public List<string> OutputLines { get; } = Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToList();
    }
}
