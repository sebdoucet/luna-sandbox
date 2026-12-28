using Luna.NetCore.Observability;
using LunaSandboxApi.Extensions;

var builder = WebApplication.CreateBuilder(args);
builder.AddLunaPodRuntime("sandbox");

builder.Services.AddSandboxApiServices(builder.Configuration);

var app = builder.Build();
app.UseCors();
app.MapSandboxEndpoints();

app.Run();
