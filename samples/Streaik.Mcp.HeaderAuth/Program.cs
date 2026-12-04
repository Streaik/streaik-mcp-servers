using Streaik.Mcp.Hosting;
using Streaik.Mcp.Servers;
using Streaik.Mcp.Servers.Simplicate;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddStreaikMcp(builder.Configuration, headerAuth: true);
var simplicate = SimplicateOptions.Read(builder.Configuration);
if (simplicate is not null)
{
    builder.Services.AddSimplicate(simplicate);
    builder.Services.AddSimplicateCors(builder.Configuration);
}
var app = builder.Build();
app.UseCors();
app.MapStreaikMcp();
if (simplicate is not null) app.MapSimplicate(simplicate);
app.MapStreaikMcpDiscovery();
await app.RunAsync();
