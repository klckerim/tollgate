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

// A second instance for the fully local fallback (SPEC §14.5): the gateway knows it as provider `mock-b`, and the
// `local-fallback` alias goes `mock` → `mock-b`. Its own token (`aspire secret get Parameters:mock-b-control-token`),
// and port 5091, because the launch profile's 5090 is taken by the first instance.
var mockBControlToken = builder.AddParameter(
    "mock-b-control-token",
    new GenerateParameterDefault { MinLength = 32, Special = false },
    secret: true,
    persist: true);

var mockProviderB = builder.AddDotnetProject("mockprovider-b", "../Weir.MockProvider/Weir.MockProvider.csproj")
    .WithEndpoint("http", endpoint => endpoint.Port = 5091)
    .WithEnvironment("MockProvider__ControlToken", mockBControlToken)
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
    .WithEnvironment("Weir__Providers__mock-b__BaseUrl", ReferenceExpression.Create($"{mockProviderB.GetEndpoint("http")}/v1"))
    .WaitFor(mockProvider)
    .WaitFor(mockProviderB)
    // The chaos switch (SPEC §14.4): the gateway calls each instance's /_control/mode with its token, so the token
    // never reaches the browser.
    .WithEnvironment("Weir__Admin__MockControl__Targets__a__BaseUrl", mockProvider.GetEndpoint("http"))
    .WithEnvironment("Weir__Admin__MockControl__Targets__a__Token", mockControlToken)
    .WithEnvironment("Weir__Admin__MockControl__Targets__b__BaseUrl", mockProviderB.GetEndpoint("http"))
    .WithEnvironment("Weir__Admin__MockControl__Targets__b__Token", mockBControlToken)
    .WithEnvironment("Weir__Admin__ApiKey", adminApiKey)
    .WithEnvironment(PassDashboardUrl)
    .WithHttpHealthCheck("/health/ready");

// The Console (SPEC §14.2): Vite's dev server serves the SPA and forwards /v1 and /admin to the gateway, so the
// browser sees one origin. Fixed port 5070 (next to the gateway's 5080 and MockProvider's 5090/5091; not Vite's default
// 5173, which other local projects take) so the address is the same on every start. AddViteApp registers the endpoint
// and passes the allocated target port as PORT, which vite.config.ts reads.
builder.AddViteApp("console", "../Weir.Console")
    // Install from the lock file only, without package install scripts, as scripts/verify.sh does: `npm install` could
    // re-resolve versions and run a dependency's install script on the developer's machine.
    .WithNpm(installCommand: "ci", installArgs: ["--ignore-scripts", "--no-audit", "--no-fund"])
    .WithEndpoint("http", endpoint => endpoint.Port = 5070)
    .WithEnvironment("WEIR_GATEWAY_URL", gateway.GetEndpoint("http"))
    // Aspire passes NODE_ENV=production because the AppHost runs as Production; under the dev server that turns off
    // import.meta.env.DEV (the key screen's local-key hint) and React's development checks. This is a dev server.
    .WithEnvironment("NODE_ENV", "development")
    .WaitFor(gateway);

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
