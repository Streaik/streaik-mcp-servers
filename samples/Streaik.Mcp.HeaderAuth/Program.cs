using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;
using Streaik.Mcp.Servers.Simplicate;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: true);
builder.Services.AddSimplicate();
builder.Services.AddSimplicateCors(builder.Configuration);
var app = builder.Build();
app.UseCors();
app.MapStreaikMcp();
app.MapSimplicateHeaderAuth();
app.MapStreaikMcpDiscovery();
await app.RunAsync();
