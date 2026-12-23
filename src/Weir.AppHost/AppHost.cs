using Microsoft.Extensions.DependencyInjection;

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
    .AddDatabase("weir");

// MockProvider (SPEC §5.8): the Development-only `mock` alias points at it. Its control token is generated once and
// kept like the database password (`aspire secret get Parameters:mock-control-token`).
var mockControlToken = builder.AddParameter(
    "mock-control-token",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

var mockProvider = builder.AddDotnetProject("mockprovider", "../Weir.MockProvider/Weir.MockProvider.csproj")
    .WithEnvironment("MockProvider__ControlToken", mockControlToken)
    .WithHttpHealthCheck("/health/live");

// Admin key for /admin and the Console (SPEC §14.3), generated once and kept like the other secrets
// (`aspire secret get Parameters:admin-api-key`). Production leaves it unset, so /admin doesn't exist there.
var adminApiKey = builder.AddParameter(
    "admin-api-key",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

// The gateway has no service discovery: it gets MockProvider's address as the `mock` provider's BaseUrl, which
// overrides the localhost default in its appsettings.Development.json.
var gateway = builder.AddDotnetProject("gateway", "../Weir.Gateway/Weir.Gateway.csproj")
    .WithReference(database)
    .WaitFor(database)
    .WithEnvironment("Weir__Providers__mock__BaseUrl", ReferenceExpression.Create($"{mockProvider.GetEndpoint("http")}/v1"))
    .WaitFor(mockProvider)
    .WithEnvironment("Weir__Admin__ApiKey", adminApiKey)
    .WithEnvironment(PassDashboardUrl)
    .WithHttpHealthCheck("/health/ready");

// k6 only (load/README.md): every k6 request comes from one address, so the per-IP limiter would answer 429 long
// before the measurement means anything. Opt-in per run (`LoadTest__IpPermitsPerMinute=100000`); unset, the
// gateway keeps its configured limit.
if (builder.Configuration["LoadTest:IpPermitsPerMinute"] is { Length: > 0 } ipPermits)
{
    gateway.WithEnvironment("Weir__IpRateLimit__PermitsPerMinute", ipPermits);
}

builder.Build().Run();

// The Console links each request to its trace (SPEC §14.4), so the gateway needs the dashboard's address. Its port is
// allocated per AppHost start, so it can't be configured: environment callbacks run after endpoints are allocated, and
// the dashboard is a resource of the model by then. Same lookup as Aspire's own OTLP wiring (resource
// "aspire-dashboard", endpoint "https", else "http"). Not found (dashboard disabled, or a renamed resource in a later
// Aspire version) → the variable stays unset and /admin/info returns dashboardUrl: null: the Console only loses its
// trace links.
static void PassDashboardUrl(EnvironmentCallbackContext context)
{
    var model = context.ExecutionContext.Services.GetRequiredService<DistributedApplicationModel>();
    if (model.Resources.FirstOrDefault(r => r.Name == "aspire-dashboard") is not IResourceWithEndpoints dashboard)
    {
        return;
    }

    var https = dashboard.GetEndpoint("https");
    var endpoint = https.Exists ? https : dashboard.GetEndpoint("http");
    if (endpoint.Exists)
    {
        context.EnvironmentVariables["Weir__Admin__DashboardUrl"] = endpoint;
    }
}
