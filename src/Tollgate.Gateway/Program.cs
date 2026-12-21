using Tollgate.Gateway.Endpoints;
using Tollgate.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var app = builder.Build();

app.MapHealthEndpoints();

app.Run();
