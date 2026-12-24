using Weir.Gateway.Admin;
using Weir.Gateway.Auth;
using Weir.Gateway.Budget;
using Weir.Gateway.Cli;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Providers;
using Weir.Gateway.RateLimiting;
using Weir.Gateway.Routing;
using Weir.Gateway.Usage;
using Weir.ServiceDefaults;

if (TenantsCli.IsInvocation(args))
{
    return await TenantsCli.RunFromCommandLineAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddData();
builder.AddAuth();
builder.AddAdmin();
builder.AddAliasRouting();
builder.AddBudget();
builder.AddProviderClients();
builder.AddUsage();
builder.AddChatCompletions();
builder.AddRateLimiting();

var app = builder.Build();

app.UseRequestId();
app.UseTrustedForwardedHeaders();
app.UseRequestMetrics();
app.UseOpenAiErrorHandler();
app.UseClientIpRateLimit();
app.UseAuthentication();
app.UseAuthorization();
app.UseTenantRateLimit();
app.UseChatCompletionConcurrencyLimit();

app.MapHealthEndpoints();
app.MapV1Endpoints();
app.MapAdminEndpoints();

await app.RunAsync();
return 0;
