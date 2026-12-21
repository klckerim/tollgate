using Tollgate.Gateway.Auth;
using Tollgate.Gateway.Cli;
using Tollgate.Gateway.Data;
using Tollgate.Gateway.Endpoints;
using Tollgate.Gateway.Providers;
using Tollgate.Gateway.Routing;
using Tollgate.ServiceDefaults;

if (TenantsCli.IsInvocation(args))
{
    return await TenantsCli.RunFromCommandLineAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddData();
builder.AddAuth();
builder.AddAliasRouting();
builder.AddProviderClients();

var app = builder.Build();

app.UseOpenAiErrorHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthEndpoints();
app.MapV1Endpoints();

await app.RunAsync();
return 0;
