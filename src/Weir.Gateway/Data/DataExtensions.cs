using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Weir.Gateway.Data;

public static class DataExtensions
{
    /// <summary>The name of the connection string (<c>ConnectionStrings:weir</c>) and of the AppHost database.</summary>
    public const string ConnectionName = "weir";

    public static TBuilder AddData<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(ConnectionName)))
        {
            throw new InvalidOperationException(
                $"Connection string 'ConnectionStrings:{ConnectionName}' is not configured. "
                + "Locally, run src/Weir.AppHost or set it with `dotnet user-secrets`.");
        }

        builder.AddNpgsqlDbContext<WeirDbContext>(ConnectionName, settings =>
            // No automatic retries: a retried reserve or settle could count tokens twice, and EF's retrying
            // execution strategy rejects the explicit transactions the budget uses (SPEC §5.4).
            settings.DisableRetry = true);

        builder.Services.AddOptions<DatabaseOptions>()
            .Bind(builder.Configuration.GetSection(DatabaseOptions.SectionName))
            .Validate(options => options.MigrationRetryDelay > TimeSpan.Zero, "Database:MigrationRetryDelay must be positive.")
            .Validate(
                options => options.MigrationRetryMaxDelay >= options.MigrationRetryDelay,
                "Database:MigrationRetryMaxDelay must not be shorter than Database:MigrationRetryDelay.")
            .ValidateOnStart();

        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<MigrationState>();
        builder.Services.AddHostedService<DatabaseMigrationService>();
        builder.Services.AddHealthChecks().AddCheck<MigrationHealthCheck>("migrations");

        return builder;
    }
}
