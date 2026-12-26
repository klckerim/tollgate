using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weir.Gateway.Auth;
using Weir.Gateway.Budget;
using Weir.Gateway.Data;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Cli;

/// <summary>
/// <c>tenants create | deactivate | list</c> (SPEC §5.2). Runs instead of the web host when the first argument is
/// <c>tenants</c>. Exit codes: 0 success, 1 the operation failed, 2 invalid arguments.
/// </summary>
public static class TenantsCli
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int InvalidArguments = 2;

    private const string AliasesSection = "Weir:Aliases";

    private const string Usage = """
        Usage:
          tenants create --name <name> --daily-limit <tokens> --rpm <requests> --aliases <a,b,...>
          tenants deactivate --name <name>
          tenants list
        """;

    public static bool IsInvocation(string[] args) => args is ["tenants", ..];

    /// <summary>Entry point from Program.cs: the gateway's configuration sources, the console and Ctrl+C.</summary>
    public static async Task<int> RunFromCommandLineAsync(string[] args)
    {
        // Same configuration sources as the gateway (appsettings, environment variables, user-secrets in
        // Development). Args = []: the CLI arguments are not configuration.
        var configuration = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] }).Configuration;

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        return await RunAsync(args, configuration, Console.Out, Console.Error, TimeProvider.System, cancellation.Token);
    }

    /// <summary>
    /// Runs a command. The API key of a new tenant is the only thing written to <paramref name="output"/>, so it can
    /// be captured by a script; messages go to <paramref name="error"/>. Nothing here goes through a logger.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        IConfiguration configuration,
        TextWriter output,
        TextWriter error,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (!IsInvocation(args) || args.Length < 2)
        {
            return await UsageErrorAsync(error, null);
        }

        if (!TryParseOptions(args[2..], out var options, out var parseError))
        {
            return await UsageErrorAsync(error, parseError);
        }

        // Validate everything that doesn't need the database before connecting to it.
        Func<CommandContext, Task<int>> execute;
        string? problem;
        switch (args[1])
        {
            case "create":
                if (!TryParseCreate(options, out var request, out problem))
                {
                    return await UsageErrorAsync(error, problem);
                }

                if (!AliasesAreConfigured(request.Aliases, configuration, out problem))
                {
                    await error.WriteLineAsync(problem);
                    return Failure;
                }

                execute = context => CreateAsync(context, request, SmallBudgetWarning(request, configuration));
                break;

            case "deactivate":
                if (!TryGetName(options, out var name, out problem) || options.Count != 1)
                {
                    return await UsageErrorAsync(error, problem ?? "deactivate takes only --name.");
                }

                execute = context => DeactivateAsync(context, name);
                break;

            case "list" when options.Count == 0:
                execute = ListAsync;
                break;

            default:
                return await UsageErrorAsync(error, null);
        }

        var connectionString = configuration.GetConnectionString(DataExtensions.ConnectionName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync(
                $"Connection string 'ConnectionStrings:{DataExtensions.ConnectionName}' is not configured.");
            return Failure;
        }

        await using var db = new WeirDbContext(
            new DbContextOptionsBuilder<WeirDbContext>().UseNpgsql(connectionString).Options);
        var commandContext = new CommandContext(db, output, error, timeProvider, cancellationToken);

        try
        {
            return await SchemaIsCurrentAsync(commandContext) ? await execute(commandContext) : Failure;
        }
        catch (Exception exception) when (
            exception is NpgsqlException and not PostgresException
            || exception is InvalidOperationException { InnerException: NpgsqlException and not PostgresException })
        {
            // Connection-level failure (EF may wrap it). Npgsql's message names host and port, never the password.
            var npgsqlException = exception as NpgsqlException ?? (NpgsqlException)exception.InnerException!;
            await error.WriteLineAsync($"Cannot reach the database: {npgsqlException.Message}");
            return Failure;
        }
        catch (Exception exception) when (exception is PostgresException or DbUpdateException)
        {
            // E.g. "28P01: password authentication failed for user …". Server messages carry no secrets.
            await error.WriteLineAsync($"Database error: {exception.GetBaseException().Message}");
            return Failure;
        }
        catch (ArgumentException)
        {
            // Not echoed: a malformed connection string could put part of it, e.g. the password, in the message.
            await error.WriteLineAsync(
                $"Connection string 'ConnectionStrings:{DataExtensions.ConnectionName}' is not valid.");
            return Failure;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cancelled.");
            return Failure;
        }
    }

    private static async Task<bool> SchemaIsCurrentAsync(CommandContext context)
    {
        // The CLI never migrates (SPEC §5.2); the gateway applies migrations at startup.
        var pending = (await context.Db.Database.GetPendingMigrationsAsync(context.CancellationToken)).ToList();
        if (pending.Count == 0)
        {
            return true;
        }

        await context.Error.WriteLineAsync(
            $"The database schema is not up to date ({pending.Count} pending migration(s): {string.Join(", ", pending)}). "
            + "Start the gateway once — it applies migrations at startup — then run this command again.");
        return false;
    }

    private static async Task<int> CreateAsync(CommandContext context, CreateRequest request, string? warning)
    {
        var now = context.TimeProvider.GetUtcNow();
        var key = ApiKeys.Generate();
        context.Db.Tenants.Add(new Tenant
        {
            Id = Guid.CreateVersion7(now),
            Name = request.Name,
            KeyHash = key.Hash,
            KeyPrefix = key.DisplayPrefix,
            DailyTokenLimit = request.DailyTokenLimit,
            RpmLimit = request.RpmLimit,
            AllowedAliases = request.Aliases,
            IsActive = true,
            CreatedAt = now,
        });

        try
        {
            // Not cancellable: if Ctrl+C landed after the insert reached the server, the tenant would exist
            // with a key nobody ever saw.
            await context.Db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_tenants_name",
        })
        {
            await context.Error.WriteLineAsync($"A tenant named '{request.Name}' already exists.");
            return Failure;
        }

        await context.Error.WriteLineAsync(
            $"Created tenant '{request.Name}' (key {key.DisplayPrefix}…). The API key is printed below once and is not stored; "
            + "keep it now.");
        if (warning is not null)
        {
            await context.Error.WriteLineAsync(warning);
        }

        await context.Output.WriteLineAsync(key.Key);
        return Success;
    }

    private static async Task<int> DeactivateAsync(CommandContext context, string name)
    {
        var updated = await context.Db.Tenants
            .Where(t => t.Name == name)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.IsActive, false), context.CancellationToken);
        if (updated == 0)
        {
            await context.Error.WriteLineAsync($"No tenant named '{name}'.");
            return Failure;
        }

        // SPEC §5.2: the gateway caches valid tenants for 60 s.
        await context.Error.WriteLineAsync(
            $"Deactivated tenant '{name}'. A running gateway may accept its key for up to 60 s more (tenant cache).");
        return Success;
    }

    private static async Task<int> ListAsync(CommandContext context)
    {
        var tenants = await context.Db.Tenants.AsNoTracking().OrderBy(t => t.Name).ToListAsync(context.CancellationToken);

        string[][] rows =
        [
            ["NAME", "KEY", "DAILY LIMIT", "RPM", "ALIASES", "ACTIVE", "CREATED (UTC)"],
            .. tenants.Select(t => new[]
            {
                t.Name,
                t.KeyPrefix + "…",
                t.DailyTokenLimit.ToString(CultureInfo.InvariantCulture),
                t.RpmLimit.ToString(CultureInfo.InvariantCulture),
                string.Join(",", t.AllowedAliases),
                t.IsActive ? "yes" : "no",
                t.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            }),
        ];

        var widths = Enumerable.Range(0, rows[0].Length).Select(column => rows.Max(row => row[column].Length)).ToArray();
        foreach (var row in rows)
        {
            await context.Output.WriteLineAsync(string.Join("  ", row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
        }

        return Success;
    }

    private static bool TryParseCreate(Dictionary<string, string> options, out CreateRequest request, out string? problem)
    {
        request = null!;
        if (options.Keys.Except(["name", "daily-limit", "rpm", "aliases"]).FirstOrDefault() is { } unknown)
        {
            problem = $"Unknown option --{unknown}.";
            return false;
        }

        if (!TryGetName(options, out var name, out problem)
            || !TryGetPositive(options, "daily-limit", long.TryParse, out long dailyLimit, out problem)
            || !TryGetPositive(options, "rpm", int.TryParse, out int rpm, out problem)
            || !TryGetAliases(options, out var aliases, out problem))
        {
            return false;
        }

        request = new CreateRequest(name, dailyLimit, rpm, aliases);
        return true;
    }

    /// <summary>A tenant may only use aliases that exist in configuration (SPEC §5.2).</summary>
    private static bool AliasesAreConfigured(List<string> aliases, IConfiguration configuration, out string? problem)
    {
        var configured = configuration.GetSection(AliasesSection).GetChildren().Select(c => c.Key).ToList();
        var unknown = aliases.Where(alias => !configured.Contains(alias, StringComparer.Ordinal)).ToList();
        if (unknown.Count == 0)
        {
            problem = null;
            return true;
        }

        var known = configured.Count == 0 ? "none" : string.Join(", ", configured.Order(StringComparer.Ordinal));
        problem = $"Unknown alias(es): {string.Join(", ", unknown)}. Configured in {AliasesSection}: {known}.";
        return false;
    }

    /// <summary>
    /// A daily limit that can't hold one request without a completion limit of its own refuses every such request, which
    /// looks like a broken key to whoever gets it (ADR-0008). Null when the limit is large enough.
    /// </summary>
    private static string? SmallBudgetWarning(CreateRequest request, IConfiguration configuration)
    {
        var caps = new CompletionCapOptions();
        configuration.GetSection("Weir:CompletionCaps").Bind(caps);
        var prompt = new PromptEstimateOptions();
        configuration.GetSection("Weir:PromptEstimate").Bind(prompt);

        var cap = request.Aliases.Max(caps.For);
        var needed = Saturating.Add(cap, prompt.Minimum);
        return request.DailyTokenLimit >= needed
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Warning: a request without max_completion_tokens reserves at least {needed:N0} tokens ({cap:N0} for the answer), more than the daily limit of {request.DailyTokenLimit:N0}. Every such request will be refused. Raise --daily-limit, or make sure the client sends a smaller limit.");
    }

    private static async Task<int> UsageErrorAsync(TextWriter error, string? problem)
    {
        if (problem is not null)
        {
            await error.WriteLineAsync(problem);
        }

        await error.WriteLineAsync(Usage);
        return InvalidArguments;
    }

    /// <summary>Parses <c>--key value</c> pairs. Every option takes exactly one value.</summary>
    private static bool TryParseOptions(string[] args, out Dictionary<string, string> options, out string? problem)
    {
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        problem = null;
        for (var i = 0; i < args.Length; i += 2)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || args[i].Length == 2)
            {
                problem = $"Unexpected argument '{args[i]}'.";
                return false;
            }

            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                problem = $"Option {args[i]} needs a value.";
                return false;
            }

            if (!options.TryAdd(args[i][2..], args[i + 1]))
            {
                problem = $"Option {args[i]} is given twice.";
                return false;
            }
        }

        return true;
    }

    private static bool TryGetName(Dictionary<string, string> options, out string name, out string? problem)
    {
        name = options.GetValueOrDefault("name", string.Empty).Trim();
        problem = name.Length switch
        {
            0 => "--name is required.",
            > 100 => "--name must be at most 100 characters.",
            _ when name.Any(char.IsControl) => "--name must not contain control characters.",
            _ => null,
        };
        return problem is null;
    }

    private delegate bool Parser<T>(string text, NumberStyles style, IFormatProvider provider, out T value);

    private static bool TryGetPositive<T>(
        Dictionary<string, string> options, string option, Parser<T> parse, out T value, out string? problem)
        where T : System.Numerics.INumber<T>
    {
        if (!options.TryGetValue(option, out var text)
            || !parse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            || value <= T.Zero)
        {
            value = T.Zero;
            problem = $"--{option} must be a positive whole number.";
            return false;
        }

        problem = null;
        return true;
    }

    private static bool TryGetAliases(Dictionary<string, string> options, out List<string> aliases, out string? problem)
    {
        aliases = options.GetValueOrDefault("aliases", string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (aliases.Count == 0)
        {
            problem = "--aliases needs at least one alias.";
            return false;
        }

        problem = null;
        return true;
    }

    private sealed record CreateRequest(string Name, long DailyTokenLimit, int RpmLimit, List<string> Aliases);

    private sealed record CommandContext(
        WeirDbContext Db,
        TextWriter Output,
        TextWriter Error,
        TimeProvider TimeProvider,
        CancellationToken CancellationToken);
}
