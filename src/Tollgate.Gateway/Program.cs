using Tollgate.Gateway.Data;
using Tollgate.Gateway.Endpoints;
using Tollgate.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddData();

var app = builder.Build();

app.MapHealthEndpoints();

app.Run();
