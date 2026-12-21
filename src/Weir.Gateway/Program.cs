using Weir.Gateway.Auth;
using Weir.Gateway.Budget;
using Weir.Gateway.Cli;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;
using Weir.ServiceDefaults;

if (TenantsCli.IsInvocation(args))
{
    return await TenantsCli.RunFromCommandLineAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddData();
builder.AddAuth();
builder.AddAliasRouting();
builder.AddBudget();
builder.AddProviderClients();

var app = builder.Build();

app.UseOpenAiErrorHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthEndpoints();
app.MapV1Endpoints();

await app.RunAsync();
return 0;
