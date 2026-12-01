using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: true);
var app = builder.Build();
app.UseCors();
app.MapStreaikMcp();
app.MapStreaikMcpDiscovery();
await app.RunAsync();
