using System.ComponentModel;
using ModelContextProtocol.Server;
using OpenReferralApi.Core.Services;

namespace OpenReferralApi.Mcp.Core.Tools;

[McpServerToolType]
public sealed class SourceInspectionTools(ISourceApiInspector sourceApiInspector)
{
    private readonly ISourceApiInspector _sourceApiInspector = sourceApiInspector;

    [McpServerTool(Name = "inspect_source_api")]
    [Description("Fetches an exposed non-HSDS API endpoint or OpenAPI document and returns a compact structural digest (field types, nullability, sample values, or endpoints) suitable for designing an HSDS data mapping layer.")]
    public async Task<SourceApiDigest> InspectSourceApiAsync(
        [Description("HTTP or HTTPS URL of the source API endpoint or OpenAPI document to inspect.")] string url,
        [Description("Maximum JSON nesting depth to infer (default 5, max 8).")] int maxDepth = 5,
        [Description("Maximum properties to include per JSON object (default 40, max 100).")] int maxProperties = 40,
        CancellationToken cancellationToken = default)
    {
        var options = new SourceInspectionOptions
        {
            MaxDepth = Math.Clamp(maxDepth, 1, 8),
            MaxPropertiesPerObject = Math.Clamp(maxProperties, 5, 100)
        };

        return await _sourceApiInspector.InspectUrlAsync(url, options, cancellationToken);
    }

    [McpServerTool(Name = "inspect_source_sample")]
    [Description("Analyzes an inline JSON or OpenAPI YAML payload and returns a compact structural digest without making HTTP requests.")]
    public SourceApiDigest InspectSourceSample(
        [Description("Raw JSON or OpenAPI YAML payload string to analyze.")] string content,
        [Description("Maximum JSON nesting depth to infer (default 5, max 8).")] int maxDepth = 5,
        [Description("Maximum properties to include per JSON object (default 40, max 100).")] int maxProperties = 40)
    {
        var options = new SourceInspectionOptions
        {
            MaxDepth = Math.Clamp(maxDepth, 1, 8),
            MaxPropertiesPerObject = Math.Clamp(maxProperties, 5, 100)
        };

        return _sourceApiInspector.InspectContent(content, contentType: null, sourceUrl: null, options);
    }
}
