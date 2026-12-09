using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace OpenReferralApi.Mcp.Tests;

[TestFixture]
public class McpTransportIntegrationTests
{
    private static readonly string InitializeRequest = JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "initialize",
        @params = new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { },
            clientInfo = new { name = "test-client", version = "1.0.0" }
        }
    });

    private static readonly string ToolsListRequest = JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id = 2,
        method = "tools/list",
        @params = new { }
    });

    [Test]
    public async Task HttpMcpEndpoint_Returns404_WhenDisabledByConfig()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Specification:WarmupEnabled"] = "false",
                        ["Mcp:Enabled"] = "false"
                    });
                });
            });

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(InitializeRequest, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task HttpMcpEndpoint_RespondsToInitializeAndToolsList_WhenEnabled()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Specification:WarmupEnabled"] = "false",
                        ["Mcp:Enabled"] = "true",
                        ["Mcp:EndpointPath"] = "/mcp"
                    });
                });
            });

        using var client = factory.CreateClient();

        using var initRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(InitializeRequest, Encoding.UTF8, "application/json")
        };
        initRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        initRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var initResponse = await client.SendAsync(initRequest);
        var initBody = await initResponse.Content.ReadAsStringAsync();
        Assert.That(initResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), initBody);
        Assert.That(initBody, Does.Contain("openreferral-api-mcp"));

        using var listRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(ToolsListRequest, Encoding.UTF8, "application/json")
        };
        listRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        listRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (initResponse.Headers.TryGetValues("mcp-session-id", out var sessionIds))
        {
            listRequest.Headers.Add("mcp-session-id", sessionIds.First());
        }

        using var listResponse = await client.SendAsync(listRequest);
        var listBody = await listResponse.Content.ReadAsStringAsync();
        Assert.That(listResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), listBody);
        Assert.That(listBody, Does.Contain("discover_feed"));
        Assert.That(listBody, Does.Contain("validate_feed"));
        Assert.That(listBody, Does.Contain("test_endpoint"));
        Assert.That(listBody, Does.Contain("compare_hsds_spec"));
        Assert.That(listBody, Does.Contain("validate_payload"));
        Assert.That(listBody, Does.Contain("inspect_source_api"));
        Assert.That(listBody, Does.Contain("list_hsds_profiles"));
        Assert.That(listBody, Does.Contain("get_hsds_entity_schema"));
    }

    [Test]
    public async Task StdioMcpHost_RespondsToInitializeAndToolsList_WithCleanStdout()
    {
        var repoRoot = FindRepoRoot();
        var mcpDll = Path.Combine(repoRoot, "OpenReferralApi.Mcp", "bin", "Release", "net10.0", "OpenReferralApi.Mcp.dll");
        if (!File.Exists(mcpDll))
        {
            mcpDll = Path.Combine(repoRoot, "OpenReferralApi.Mcp", "bin", "Debug", "net10.0", "OpenReferralApi.Mcp.dll");
        }

        Assert.That(File.Exists(mcpDll), Is.True, $"Built OpenReferralApi.Mcp.dll not found at {mcpDll}");

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"\"{mcpDll}\"",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        process.Start();
        try
        {
            await process.StandardInput.WriteLineAsync(InitializeRequest);
            await process.StandardInput.FlushAsync();

            var initLine = await ReadLineWithTimeoutAsync(process.StandardOutput, TimeSpan.FromSeconds(15));
            Assert.That(initLine, Is.Not.Null);
            using var initDoc = JsonDocument.Parse(initLine!);
            Assert.That(initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString(),
                Is.EqualTo("openreferral-mcp"));

            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync(ToolsListRequest);
            await process.StandardInput.FlushAsync();

            var listLine = await ReadLineWithTimeoutAsync(process.StandardOutput, TimeSpan.FromSeconds(15));
            Assert.That(listLine, Is.Not.Null);
            Assert.That(listLine, Does.Contain("validate_payload"));
            Assert.That(listLine, Does.Contain("inspect_source_api"));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task<string?> ReadLineWithTimeoutAsync(StreamReader reader, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        return await reader.ReadLineAsync(cts.Token);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenReferralApi.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate OpenReferralApi.sln.");
    }
}
