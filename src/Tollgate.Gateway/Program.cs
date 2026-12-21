using Tollgate.Gateway.Cli;
using Tollgate.Gateway.Data;
using Tollgate.Gateway.Endpoints;
using Tollgate.ServiceDefaults;

if (TenantsCli.IsInvocation(args))
{
    return await TenantsCli.RunFromCommandLineAsync(args);
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddData();

var app = builder.Build();

app.MapHealthEndpoints();

await app.RunAsync();
return 0;
