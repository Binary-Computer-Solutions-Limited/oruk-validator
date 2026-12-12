using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using OpenReferralApi.Core.Models.Configuration;
using OpenReferralApi.Core.Models.Endpoints;
using OpenReferralApi.Core.Models.Validation;
using OpenReferralApi.Core.Services;
using OpenReferralApi.Mcp.Core.Configuration;
using OpenReferralApi.Mcp.Core.Models;
using OpenReferralApi.Mcp.Core.Services;

namespace OpenReferralApi.Mcp.Core.Tools;

[McpServerToolType]
public sealed class ValidationTools(
    IProfileDiscoveryService profileDiscoveryService,
    IOpenApiValidationService openApiValidationService,
    IEndpointTestingService endpointTestingService,
    IHsdsComplianceService hsdsComplianceService,
    IJsonValidatorService jsonValidatorService,
    ISchemaResolverService schemaResolverService,
    IHsdsSchemaCatalogService catalogService,
    IHttpClientFactory httpClientFactory,
    IOptions<OpenApiValidationServerOptions> validationServerOptions,
    IOptions<OpenReferralMcpOptions> mcpOptions,
    ILogger<ValidationTools> logger)
{
    private readonly IProfileDiscoveryService _profileDiscoveryService = profileDiscoveryService;
    private readonly IOpenApiValidationService _openApiValidationService = openApiValidationService;
    private readonly IEndpointTestingService _endpointTestingService = endpointTestingService;
    private readonly IHsdsComplianceService _hsdsComplianceService = hsdsComplianceService;
    private readonly IJsonValidatorService _jsonValidatorService = jsonValidatorService;
    private readonly ISchemaResolverService _schemaResolverService = schemaResolverService;
    private readonly IHsdsSchemaCatalogService _catalogService = catalogService;
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly OpenApiValidationServerOptions _validationServerOptions = validationServerOptions?.Value ?? new OpenApiValidationServerOptions();
    private readonly OpenReferralMcpOptions _mcpOptions = mcpOptions?.Value ?? new OpenReferralMcpOptions();
    private readonly ILogger<ValidationTools> _logger = logger;

    [McpServerTool(Name = "discover_feed")]
    [Description("Auto-discovers an Open Referral data feed's HSDS profile version and OpenAPI specification URL from its base URL.")]
    public async Task<CompactDiscoveryResult> DiscoverFeedAsync(
        [Description("Base URL of the Open Referral API (e.g. https://api.example.org).")] string baseUrl,
        [Description("Optional explicit URL to the feed's own OpenAPI specification.")] string? ownSchemaUrl = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _profileDiscoveryService.DiscoverFromBaseUrlAsync(
            ownSchemaUrl,
            baseUrl,
            authentication: null,
            cancellationToken);

        return new CompactDiscoveryResult
        {
            BaseUrl = baseUrl,
            HsdsProfileVersion = result.HsdsProfileVersion,
            HsdsProfileSchemaUrl = result.HsdsProfileSchemaUrl,
            HsdsProfileReason = result.HsdsProfileReason,
            UsedDefaultProfile = result.UsedDefaultProfile,
            FeedOpenApiSchemaUrl = result.OpenApiSchemaUrl,
            FeedOpenApiDiscovered = result.OpenApiSchema is not null
        };
    }

    [McpServerTool(Name = "validate_feed")]
    [Description("Runs deterministic Open Referral / HSDS validation against a live feed and returns a compact summary with deduplicated error clusters.")]
    public async Task<CompactValidationResult> ValidateFeedAsync(
        [Description("Base URL of the live Open Referral API to validate.")] string baseUrl,
        [Description("Optional HSDS profile version override (e.g. HSDS-UK-3.0, HSDS-UK-1.0).")] string? profile = null,
        [Description("Optional explicit URL to the feed's own OpenAPI specification.")] string? ownSchemaUrl = null,
        [Description("Maximum number of deduplicated error clusters to return (default 25).")] int? maxErrorClusters = null,
        CancellationToken cancellationToken = default)
    {
        var request = new OpenApiValidationRequest
        {
            BaseUrl = baseUrl,
            Profile = profile,
            OwnSchemaUrl = ownSchemaUrl,
            Options = new OpenApiValidationOptions
            {
                IncludeResponseBody = false,
                IncludeTestResults = true
            }
        };

        var result = await _openApiValidationService.ValidateOpenApiSpecificationAsync(request, cancellationToken);
        var clusterLimit = Math.Clamp(maxErrorClusters ?? _mcpOptions.MaxErrorClusters, 1, 100);

        return ToCompactValidationResult(result, clusterLimit);
    }

    [McpServerTool(Name = "test_endpoint")]
    [Description("Tests a single HSDS endpoint path (e.g. /services or /organizations) against a live base URL without validating the entire feed.")]
    public async Task<CompactValidationResult> TestEndpointAsync(
        [Description("Base URL of the live API (e.g. https://api.example.org).")] string baseUrl,
        [Description("Endpoint path from the HSDS spec to test (e.g. /services, /services/{id}, /organizations).")] string endpointPath,
        [Description("HSDS profile version to test against (e.g. HSDS-UK-3.0). Uses default profile if omitted.")] string? profile = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("Base URL must be provided.", nameof(baseUrl));
        }

        if (string.IsNullOrWhiteSpace(endpointPath))
        {
            throw new ArgumentException("Endpoint path must be provided.", nameof(endpointPath));
        }

        var hsdsSpec = await _catalogService.GetResolvedProfileSpecAsync(profile, cancellationToken);
        var filteredSpec = FilterSpecToSinglePath(hsdsSpec, endpointPath);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var endpointTests = await _endpointTestingService.TestEndpointsAsync(
            filteredSpec,
            baseUrl,
            new OpenApiValidationOptions { IncludeResponseBody = false, IncludeTestResults = true },
            authentication: null,
            cancellationToken);
        stopwatch.Stop();

        var synthetic = new OpenApiValidationResult
        {
            IsValid = endpointTests.All(e =>
                e.Status is EndpointTestStatus.PassedValidation or EndpointTestStatus.PassedWithWarnings or EndpointTestStatus.Skipped),
            EndpointTests = endpointTests,
            Duration = stopwatch.Elapsed,
            Metadata = new CommonValidationMetadata { Profile = profile }
        };

        return ToCompactValidationResult(synthetic, _mcpOptions.MaxErrorClusters);
    }

    [McpServerTool(Name = "compare_hsds_spec")]
    [Description("Compares a feed's OpenAPI specification URL against a canonical HSDS profile specification to identify missing endpoints and schema incompatibilities.")]
    public async Task<CompactComplianceDiffResult> CompareHsdsSpecAsync(
        [Description("URL of the feed's OpenAPI specification (JSON or YAML).")] string feedSpecUrl,
        [Description("Target HSDS profile version (e.g. HSDS-UK-3.0). Uses default profile if omitted.")] string? profile = null,
        CancellationToken cancellationToken = default)
    {
        var profiles = _catalogService.ListProfiles();
        var hsdsSpec = await _catalogService.GetResolvedProfileSpecAsync(profile, cancellationToken);

        var matchedProfile = profiles.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(profile)
                ? string.Equals(p.Profile, profile, StringComparison.OrdinalIgnoreCase)
                : p.IsDefault) ?? profiles.First();

        var fetcher = new OpenApiSpecFetcher(
            _httpClientFactory,
            _logger,
            _schemaResolverService,
            allowUserSuppliedAuth: _validationServerOptions.AllowUserSuppliedAuth);

        var feedSpec = await fetcher.FetchOpenApiSpecFromUrlAsync(feedSpecUrl, auth: null, cancellationToken, resolveReferences: true);
        var findings = _hsdsComplianceService.CompareFeedSpecAgainstHsdsProfile(feedSpec, hsdsSpec);

        var errorCount = findings.Count(f => string.Equals(f.Severity, "Error", StringComparison.OrdinalIgnoreCase));
        var warningCount = findings.Count - errorCount;

        var (clusters, truncated) = CompactErrorClusterBuilder.Build(
            findings.Select(f => (f, (string?)null)),
            _mcpOptions.MaxErrorClusters);

        return new CompactComplianceDiffResult
        {
            ProfileVersion = matchedProfile.Profile,
            FeedSpecUrl = feedSpecUrl,
            HsdsSpecUrl = matchedProfile.SpecUrl,
            IsCompliant = errorCount == 0,
            ErrorCount = errorCount,
            WarningCount = warningCount,
            Findings = clusters,
            FindingsTruncated = truncated
        };
    }

    [McpServerTool(Name = "validate_payload")]
    [Description("Validates a JSON payload offline against an HSDS entity schema or an explicit JSON Schema. Use this as a fast inner loop when authoring data mappings.")]
    public async Task<CompactPayloadValidationResult> ValidatePayloadAsync(
        [Description("Raw JSON string of the payload to validate.")] string payloadJson,
        [Description("HSDS entity name to validate against (e.g. service, organization, location, service_at_location). Required unless schemaJson is provided.")] string? entity = null,
        [Description("HSDS profile version (e.g. HSDS-UK-3.0). Uses default profile if omitted.")] string? profile = null,
        [Description("Optional inline JSON Schema string to validate against instead of looking up an HSDS entity.")] string? schemaJson = null,
        [Description("Whether additional properties not in the schema are allowed (default true).")] bool allowAdditionalProperties = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new ArgumentException("payloadJson must be provided.", nameof(payloadJson));
        }

        if (string.IsNullOrWhiteSpace(entity) && string.IsNullOrWhiteSpace(schemaJson))
        {
            throw new ArgumentException("Either 'entity' or 'schemaJson' must be provided.");
        }

        JsonElement payloadElement;
        using (var payloadDoc = JsonDocument.Parse(payloadJson))
        {
            payloadElement = payloadDoc.RootElement.Clone();
        }

        string effectiveSchemaJson;
        string? resolvedProfile = profile;
        string? resolvedEntity = entity;

        if (!string.IsNullOrWhiteSpace(schemaJson))
        {
            effectiveSchemaJson = schemaJson;
        }
        else
        {
            var entitySchema = await _catalogService.GetEntitySchemaAsync(profile, entity!, includeFullSchema: true, cancellationToken);
            if (entitySchema.Truncated || string.IsNullOrWhiteSpace(entitySchema.SchemaJson))
            {
                throw new InvalidOperationException(
                    $"Resolved schema for entity '{entitySchema.Entity}' exceeded Mcp:MaxResourceCharacters and was truncated; increase the limit to validate against it.");
            }

            effectiveSchemaJson = entitySchema.SchemaJson;
            resolvedProfile = entitySchema.Profile;
            resolvedEntity = entitySchema.Entity;
        }

        JsonElement schemaElement;
        using (var schemaDoc = JsonDocument.Parse(effectiveSchemaJson))
        {
            schemaElement = schemaDoc.RootElement.Clone();
        }

        var validationResult = await _jsonValidatorService.ValidateAsync(new ValidationRequest
        {
            JsonData = payloadElement,
            Schema = schemaElement,
            Options = new ValidationOptions
            {
                AllowAdditionalProperties = allowAdditionalProperties,
                MaxErrors = _mcpOptions.MaxErrorClusters * 4
            }
        }, cancellationToken);

        var (clusters, truncated) = CompactErrorClusterBuilder.Build(
            validationResult.Errors.Select(e => (e, (string?)null)),
            _mcpOptions.MaxErrorClusters);

        return new CompactPayloadValidationResult
        {
            IsValid = validationResult.IsValid,
            ProfileVersion = resolvedProfile,
            Entity = resolvedEntity,
            ErrorCount = validationResult.Errors.Count,
            Errors = clusters,
            ErrorsTruncated = truncated
        };
    }

    internal static CompactValidationResult ToCompactValidationResult(OpenApiValidationResult result, int maxClusters)
    {
        var allErrors = new List<(ValidationError Error, string? Endpoint)>();

        if (result.SpecificationValidation?.Errors is { Count: > 0 } specErrors)
        {
            foreach (var err in specErrors)
            {
                allErrors.Add((err, "specification"));
            }
        }

        var endpointSummaries = new List<CompactEndpointSummary>();
        foreach (var ep in result.EndpointTests)
        {
            var epLabel = $"{ep.Method} {ep.Path}".Trim();
            var epErrors = ep.ValidationErrors ?? [];
            var errorCount = epErrors.Count(e => string.Equals(e.Severity, "Error", StringComparison.OrdinalIgnoreCase));
            var warningCount = epErrors.Count - errorCount;

            endpointSummaries.Add(new CompactEndpointSummary
            {
                Method = ep.Method,
                Path = ep.Path,
                Status = ep.Status.ToString(),
                IsOptional = ep.IsOptional,
                ErrorCount = errorCount,
                WarningCount = warningCount
            });

            foreach (var err in epErrors)
            {
                allErrors.Add((err, epLabel));
            }
        }

        var totalErrors = allErrors.Count(x => string.Equals(x.Error.Severity, "Error", StringComparison.OrdinalIgnoreCase));
        var totalWarnings = allErrors.Count - totalErrors;
        var (clusters, truncated) = CompactErrorClusterBuilder.Build(allErrors, maxClusters);

        return new CompactValidationResult
        {
            IsValid = result.IsValid,
            ProfileVersion = result.Metadata?.Profile,
            DurationMs = (long)result.Duration.TotalMilliseconds,
            TotalErrors = totalErrors,
            TotalWarnings = totalWarnings,
            EndpointsTested = result.EndpointTests.Count(e => e.IsTested),
            EndpointsPassed = result.EndpointTests.Count(e =>
                e.Status is EndpointTestStatus.PassedValidation or EndpointTestStatus.PassedWithWarnings),
            EndpointsFailed = result.EndpointTests.Count(e =>
                e.Status is EndpointTestStatus.FailedValidation or EndpointTestStatus.Error),
            Endpoints = endpointSummaries,
            ErrorClusters = clusters,
            ErrorClustersTruncated = truncated,
            Notifications = result.Notifications
        };
    }

    private static JsonObject FilterSpecToSinglePath(JsonObject fullSpec, string endpointPath)
    {
        var normalizedTarget = endpointPath.StartsWith('/') ? endpointPath : $"/{endpointPath}";
        var cloned = JsonNode.Parse(fullSpec.ToJsonString()) as JsonObject
                     ?? throw new InvalidOperationException("Failed to clone OpenAPI specification.");

        if (cloned["paths"] is not JsonObject pathsObj)
        {
            throw new InvalidOperationException("HSDS specification does not contain a 'paths' object.");
        }

        var matchedEntries = pathsObj
            .Where(kvp =>
                string.Equals(kvp.Key, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(kvp.Key.TrimEnd('/'), normalizedTarget.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matchedEntries.Count == 0)
        {
            var available = string.Join(", ", pathsObj.Select(kvp => kvp.Key).Take(15));
            throw new KeyNotFoundException($"Endpoint path '{endpointPath}' was not found in the HSDS specification. Available paths: {available}");
        }

        var filteredPaths = new JsonObject();
        foreach (var (key, value) in matchedEntries)
        {
            filteredPaths[key] = value?.DeepClone();
        }

        cloned["paths"] = filteredPaths;
        return cloned;
    }
}
