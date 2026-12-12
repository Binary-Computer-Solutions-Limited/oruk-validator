using System.Text.Json.Serialization;
using OpenReferralApi.Core.Models.Validation;

namespace OpenReferralApi.Mcp.Core.Models;

public sealed class CompactDiscoveryResult
{
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; init; } = string.Empty;

    [JsonPropertyName("hsdsProfileVersion")]
    public string? HsdsProfileVersion { get; init; }

    [JsonPropertyName("hsdsProfileSchemaUrl")]
    public string? HsdsProfileSchemaUrl { get; init; }

    [JsonPropertyName("hsdsProfileReason")]
    public string? HsdsProfileReason { get; init; }

    [JsonPropertyName("usedDefaultProfile")]
    public bool UsedDefaultProfile { get; init; }

    [JsonPropertyName("feedOpenApiSchemaUrl")]
    public string? FeedOpenApiSchemaUrl { get; init; }

    [JsonPropertyName("feedOpenApiDiscovered")]
    public bool FeedOpenApiDiscovered { get; init; }
}

public sealed class CompactErrorCluster
{
    [JsonPropertyName("severity")]
    public string Severity { get; init; } = "Error";

    [JsonPropertyName("errorCode")]
    public string ErrorCode { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("message")]
    public string Message { get; init; } = string.Empty;

    [JsonPropertyName("occurrences")]
    public int Occurrences { get; init; }

    [JsonPropertyName("sampleRecordIds")]
    public List<string> SampleRecordIds { get; init; } = [];

    [JsonPropertyName("endpoints")]
    public List<string> Endpoints { get; init; } = [];
}

public sealed class CompactEndpointSummary
{
    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("isOptional")]
    public bool IsOptional { get; init; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; init; }

    [JsonPropertyName("warningCount")]
    public int WarningCount { get; init; }
}

public sealed class CompactValidationResult
{
    [JsonPropertyName("isValid")]
    public bool IsValid { get; init; }

    [JsonPropertyName("profileVersion")]
    public string? ProfileVersion { get; init; }

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; init; }

    [JsonPropertyName("totalErrors")]
    public int TotalErrors { get; init; }

    [JsonPropertyName("totalWarnings")]
    public int TotalWarnings { get; init; }

    [JsonPropertyName("endpointsTested")]
    public int EndpointsTested { get; init; }

    [JsonPropertyName("endpointsPassed")]
    public int EndpointsPassed { get; init; }

    [JsonPropertyName("endpointsFailed")]
    public int EndpointsFailed { get; init; }

    [JsonPropertyName("endpoints")]
    public List<CompactEndpointSummary> Endpoints { get; init; } = [];

    [JsonPropertyName("errorClusters")]
    public List<CompactErrorCluster> ErrorClusters { get; init; } = [];

    [JsonPropertyName("errorClustersTruncated")]
    public bool ErrorClustersTruncated { get; init; }

    [JsonPropertyName("notifications")]
    public List<string> Notifications { get; init; } = [];
}

public sealed class CompactComplianceDiffResult
{
    [JsonPropertyName("profileVersion")]
    public string ProfileVersion { get; init; } = string.Empty;

    [JsonPropertyName("feedSpecUrl")]
    public string FeedSpecUrl { get; init; } = string.Empty;

    [JsonPropertyName("hsdsSpecUrl")]
    public string HsdsSpecUrl { get; init; } = string.Empty;

    [JsonPropertyName("isCompliant")]
    public bool IsCompliant { get; init; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; init; }

    [JsonPropertyName("warningCount")]
    public int WarningCount { get; init; }

    [JsonPropertyName("findings")]
    public List<CompactErrorCluster> Findings { get; init; } = [];

    [JsonPropertyName("findingsTruncated")]
    public bool FindingsTruncated { get; init; }
}

public sealed class CompactPayloadValidationResult
{
    [JsonPropertyName("isValid")]
    public bool IsValid { get; init; }

    [JsonPropertyName("profileVersion")]
    public string? ProfileVersion { get; init; }

    [JsonPropertyName("entity")]
    public string? Entity { get; init; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; init; }

    [JsonPropertyName("errors")]
    public List<CompactErrorCluster> Errors { get; init; } = [];

    [JsonPropertyName("errorsTruncated")]
    public bool ErrorsTruncated { get; init; }
}

public sealed class HsdsProfileCatalogEntry
{
    [JsonPropertyName("profile")]
    public string Profile { get; init; } = string.Empty;

    [JsonPropertyName("specUrl")]
    public string SpecUrl { get; init; } = string.Empty;

    [JsonPropertyName("isDefault")]
    public bool IsDefault { get; init; }
}

public sealed class HsdsEntityListResult
{
    [JsonPropertyName("profile")]
    public string Profile { get; init; } = string.Empty;

    [JsonPropertyName("specUrl")]
    public string SpecUrl { get; init; } = string.Empty;

    [JsonPropertyName("entities")]
    public List<string> Entities { get; init; } = [];

    [JsonPropertyName("endpoints")]
    public List<string> Endpoints { get; init; } = [];
}

public sealed class HsdsPropertySummary
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "unknown";

    [JsonPropertyName("required")]
    public bool Required { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

public sealed class HsdsEntitySchemaResult
{
    [JsonPropertyName("profile")]
    public string Profile { get; init; } = string.Empty;

    [JsonPropertyName("entity")]
    public string Entity { get; init; } = string.Empty;

    [JsonPropertyName("resolvedFrom")]
    public string ResolvedFrom { get; init; } = string.Empty;

    [JsonPropertyName("requiredFields")]
    public List<string> RequiredFields { get; init; } = [];

    [JsonPropertyName("properties")]
    public Dictionary<string, HsdsPropertySummary> Properties { get; init; } = [];

    [JsonPropertyName("schema")]
    public string? SchemaJson { get; init; }

    [JsonPropertyName("truncated")]
    public bool Truncated { get; init; }
}

public static class CompactErrorClusterBuilder
{
    public static (List<CompactErrorCluster> Clusters, bool Truncated) Build(
        IEnumerable<(ValidationError Error, string? Endpoint)> items,
        int maxClusters)
    {
        var grouped = items
            .GroupBy(x => (
                Severity: x.Error.Severity ?? "Error",
                ErrorCode: x.Error.ErrorCode ?? string.Empty,
                Path: x.Error.Path ?? string.Empty,
                Message: x.Error.Message ?? string.Empty))
            .OrderByDescending(g => string.Equals(g.Key.Severity, "Error", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key.Path, StringComparer.Ordinal)
            .ToList();

        var truncated = grouped.Count > maxClusters;
        var clusters = grouped
            .Take(maxClusters)
            .Select(g => new CompactErrorCluster
            {
                Severity = g.Key.Severity,
                ErrorCode = g.Key.ErrorCode,
                Path = g.Key.Path,
                Message = g.Key.Message,
                Occurrences = g.Count(),
                SampleRecordIds = [.. g
                    .Select(x => x.Error.RecordId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .Take(5)],
                Endpoints = [.. g
                    .Select(x => x.Endpoint)
                    .Where(ep => !string.IsNullOrWhiteSpace(ep))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .Take(5)]
            })
            .ToList();

        return (clusters, truncated);
    }
}
