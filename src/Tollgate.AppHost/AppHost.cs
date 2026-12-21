var builder = DistributedApplication.CreateBuilder(args);

// Same major version as the tests' Testcontainers image. The volume keeps tenants between runs.
var database = builder.AddPostgres("postgres")
    .WithImageTag("17-alpine")
    .WithDataVolume()
    .AddDatabase("tollgate");

builder.AddDotnetProject("gateway", "../Tollgate.Gateway/Tollgate.Gateway.csproj")
    .WithReference(database)
    .WaitFor(database)
    // The gateway has no launchSettings.json, so its endpoint is declared here.
    .WithHttpEndpoint()
    .WithHttpHealthCheck("/health/ready");

builder.Build().Run();
