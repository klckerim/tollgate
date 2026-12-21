var builder = DistributedApplication.CreateBuilder(args);

// Generated once, then kept in the AppHost's secrets (`aspire secret get Parameters:postgres-password`), so the
// password survives restarts along with the data volume.
var postgresPassword = builder.AddParameter(
    "postgres-password",
    new GenerateParameterDefault { MinLength = 24, Special = false },
    secret: true,
    persist: true);

// Fixed host port so the tenants CLI can reach the local database; not 5432, which a local PostgreSQL may use.
// Same major version as the tests' Testcontainers image. The volume keeps tenants between runs.
var database = builder.AddPostgres("postgres", password: postgresPassword, port: 55432)
    .WithImageTag("17-alpine")
    .WithDataVolume()
    .AddDatabase("tollgate");

builder.AddDotnetProject("gateway", "../Tollgate.Gateway/Tollgate.Gateway.csproj")
    .WithReference(database)
    .WaitFor(database)
    .WithHttpHealthCheck("/health/ready");

builder.Build().Run();
