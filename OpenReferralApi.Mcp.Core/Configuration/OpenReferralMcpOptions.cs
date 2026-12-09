namespace OpenReferralApi.Mcp.Core.Configuration;

public sealed class OpenReferralMcpOptions
{
    public const string SectionName = "Mcp";

    /// <summary>
    /// Enables the Streamable HTTP MCP endpoint inside the ASP.NET Core host.
    /// Defaults to false so production deployments opt in explicitly.
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// Route prefix for the Streamable HTTP MCP endpoint.
    /// </summary>
    public string EndpointPath { get; set; } = "/mcp";

    /// <summary>
    /// Maximum number of deduplicated error clusters returned in a single tool response
    /// to keep payloads small for local LLM context windows.
    /// </summary>
    public int MaxErrorClusters { get; set; } = 25;

    /// <summary>
    /// Maximum number of characters returned by schema/example resource calls before truncation.
    /// </summary>
    public int MaxResourceCharacters { get; set; } = 65536;

    /// <summary>
    /// Optional directory containing canonical mock fixture JSON files (e.g. OpenReferralApi/Mocks).
    /// </summary>
    public string? MocksDirectory { get; set; }
}
