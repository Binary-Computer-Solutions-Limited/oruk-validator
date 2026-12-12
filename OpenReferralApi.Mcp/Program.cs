using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenReferralApi.Core.Extensions;
using OpenReferralApi.Mcp.Core.Extensions;

var builder = Host.CreateApplicationBuilder(args);

var appSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
builder.Configuration
    .AddJsonFile(appSettingsPath, optional: true, reloadOnChange: false)
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
    .AddEnvironmentVariables("ORUK_API_");

var urlsJson = Environment.GetEnvironmentVariable("ORUK_API_Specification__UrlsJson");
if (!string.IsNullOrEmpty(urlsJson))
{
    var patch = $"{{\"Specification\":{{\"Urls\":{urlsJson}}}}}";
    using var urlsPatchStream = new MemoryStream(Encoding.UTF8.GetBytes(patch));
    builder.Configuration.AddJsonStream(urlsPatchStream);
}

// Stdio MCP reserves stdout exclusively for JSON-RPC frames; route all logs to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

builder.Services.AddOpenReferralCore(builder.Configuration);
builder.Services.AddOpenReferralMcpCore(builder.Configuration);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new()
        {
            Name = "openreferral-mcp",
            Version = "1.0.0"
        };
    })
    .WithStdioServerTransport()
    .WithOpenReferralToolsAndResources();

var host = builder.Build();
await host.RunAsync();
