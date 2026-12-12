using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenReferralApi.Core.Models.Configuration;
using OpenReferralApi.Core.Services;
using OpenReferralApi.Mcp.Core.Configuration;
using OpenReferralApi.Mcp.Core.Models;

namespace OpenReferralApi.Mcp.Core.Services;

public interface IHsdsSchemaCatalogService
{
    IReadOnlyList<HsdsProfileCatalogEntry> ListProfiles();

    Task<JsonObject> GetResolvedProfileSpecAsync(string? profile, CancellationToken cancellationToken = default);

    Task<HsdsEntityListResult> ListEntitiesAsync(string? profile, CancellationToken cancellationToken = default);

    Task<HsdsEntitySchemaResult> GetEntitySchemaAsync(
        string? profile,
        string entity,
        bool includeFullSchema = true,
        CancellationToken cancellationToken = default);

    Task<string> GetMockExampleAsync(string variant, string name, CancellationToken cancellationToken = default);

    IReadOnlyList<string> ListMockExamples();
}

public sealed class HsdsSchemaCatalogService(
    IHttpClientFactory httpClientFactory,
    ISchemaResolverService schemaResolverService,
    IMemoryCache memoryCache,
    IOptions<SpecificationOptions> specificationOptions,
    IOptions<OpenApiValidationServerOptions> validationServerOptions,
    IOptions<OpenReferralMcpOptions> mcpOptions,
    ILogger<HsdsSchemaCatalogService> logger) : IHsdsSchemaCatalogService
{
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly ISchemaResolverService _schemaResolverService = schemaResolverService ?? throw new ArgumentNullException(nameof(schemaResolverService));
    private readonly IMemoryCache _memoryCache = memoryCache ?? throw new ArgumentNullException(nameof(memoryCache));
    private readonly SpecificationOptions _specOptions = specificationOptions?.Value ?? new SpecificationOptions();
    private readonly OpenApiValidationServerOptions _validationServerOptions = validationServerOptions?.Value ?? new OpenApiValidationServerOptions();
    private readonly OpenReferralMcpOptions _mcpOptions = mcpOptions?.Value ?? new OpenReferralMcpOptions();
    private readonly ILogger<HsdsSchemaCatalogService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public IReadOnlyList<HsdsProfileCatalogEntry> ListProfiles()
    {
        return _specOptions.Urls
            .OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new HsdsProfileCatalogEntry
            {
                Profile = kvp.Key,
                SpecUrl = kvp.Value,
                IsDefault = string.Equals(kvp.Key, _specOptions.DefaultProfileVersion, StringComparison.OrdinalIgnoreCase)
            })
            .ToList();
    }

    public async Task<JsonObject> GetResolvedProfileSpecAsync(string? profile, CancellationToken cancellationToken = default)
    {
        var (resolvedProfile, specUrl) = ResolveProfileUrl(profile);
        var cacheKey = $"mcp:hsds-spec:{resolvedProfile.ToUpperInvariant()}";

        if (_memoryCache.TryGetValue(cacheKey, out string? cachedJson) && !string.IsNullOrEmpty(cachedJson))
        {
            if (JsonNode.Parse(cachedJson) is JsonObject cachedObj)
            {
                return cachedObj;
            }
        }

        var fetcher = new OpenApiSpecFetcher(
            _httpClientFactory,
            _logger,
            _schemaResolverService,
            allowUserSuppliedAuth: _validationServerOptions.AllowUserSuppliedAuth);

        var spec = await fetcher.FetchOpenApiSpecFromUrlAsync(specUrl, auth: null, cancellationToken, resolveReferences: true);
        var serialized = spec.ToJsonString(CompactJsonOptions);

        _memoryCache.Set(cacheKey, serialized, new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(30),
            Size = serialized.Length * sizeof(char)
        });

        return spec;
    }

    public async Task<HsdsEntityListResult> ListEntitiesAsync(string? profile, CancellationToken cancellationToken = default)
    {
        var (resolvedProfile, specUrl) = ResolveProfileUrl(profile);
        var spec = await GetResolvedProfileSpecAsync(resolvedProfile, cancellationToken);

        var entities = ExtractSchemaMap(spec).Keys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var endpoints = new List<string>();
        if (spec["paths"] is JsonObject pathsObj)
        {
            foreach (var (path, node) in pathsObj)
            {
                if (node is not JsonObject pathItem)
                {
                    continue;
                }

                foreach (var (method, _) in pathItem)
                {
                    if (method is "get" or "post" or "put" or "delete" or "patch")
                    {
                        endpoints.Add($"{method.ToUpperInvariant()} {path}");
                    }
                }
            }
        }

        return new HsdsEntityListResult
        {
            Profile = resolvedProfile,
            SpecUrl = specUrl,
            Entities = entities,
            Endpoints = endpoints
        };
    }

    public async Task<HsdsEntitySchemaResult> GetEntitySchemaAsync(
        string? profile,
        string entity,
        bool includeFullSchema = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity))
        {
            throw new ArgumentException("Entity name must be provided.", nameof(entity));
        }

        var (resolvedProfile, _) = ResolveProfileUrl(profile);
        var spec = await GetResolvedProfileSpecAsync(resolvedProfile, cancellationToken);
        var schemas = ExtractSchemaMap(spec);

        var (matchedName, schemaNode, resolvedFrom) = FindEntitySchema(spec, schemas, entity.Trim());
        if (schemaNode is null)
        {
            // Try dereferencing top-level path entities to locate nested sub-entities (e.g. "location" inside service_at_location)
            (matchedName, schemaNode, resolvedFrom) = await FindNestedSubEntityAsync(schemas, entity.Trim(), cancellationToken);
        }

        if (schemaNode is null)
        {
            var available = string.Join(", ", schemas.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).Take(25));
            throw new KeyNotFoundException($"Entity schema '{entity}' was not found in profile '{resolvedProfile}'. Available entities: {available}");
        }

        schemaNode = await DereferenceRootSchemaAsync(spec, schemaNode, cancellationToken);

        var (requiredFields, propertiesSummary) = SummarizeEntitySchema(schemaNode);

        string? outputJson = null;
        var truncated = false;
        if (includeFullSchema)
        {
            var rawJson = schemaNode.ToJsonString(CompactJsonOptions);
            var maxChars = _mcpOptions.MaxResourceCharacters;
            truncated = maxChars > 0 && rawJson.Length > maxChars;
            outputJson = truncated ? rawJson[..maxChars] : rawJson;
        }

        return new HsdsEntitySchemaResult
        {
            Profile = resolvedProfile,
            Entity = matchedName,
            ResolvedFrom = resolvedFrom,
            RequiredFields = requiredFields,
            Properties = propertiesSummary,
            SchemaJson = outputJson,
            Truncated = truncated
        };
    }

    public async Task<string> GetMockExampleAsync(string variant, string name, CancellationToken cancellationToken = default)
    {
        var mocksRoot = ResolveMocksDirectory();
        if (mocksRoot is null)
        {
            throw new DirectoryNotFoundException("Mocks directory is not configured or does not exist.");
        }

        if (string.IsNullOrWhiteSpace(variant) || string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Both variant and name must be provided.");
        }

        var safeVariant = Path.GetFileName(variant.Trim());
        var safeFileName = Path.GetFileName(name.Trim());
        if (!safeFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            safeFileName += ".json";
        }

        var fullRoot = Path.GetFullPath(mocksRoot);
        var candidatePath = Path.GetFullPath(Path.Combine(fullRoot, safeVariant, safeFileName));

        if (!candidatePath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Access outside the configured mocks directory is not allowed.");
        }

        if (!File.Exists(candidatePath))
        {
            throw new FileNotFoundException($"Mock fixture '{safeVariant}/{safeFileName}' was not found.");
        }

        return await File.ReadAllTextAsync(candidatePath, cancellationToken);
    }

    public IReadOnlyList<string> ListMockExamples()
    {
        var mocksRoot = ResolveMocksDirectory();
        if (mocksRoot is null)
        {
            return [];
        }

        var fullRoot = Path.GetFullPath(mocksRoot);
        return Directory.EnumerateFiles(fullRoot, "*.json", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(fullRoot, path).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal (string Profile, string SpecUrl) ResolveProfileUrl(string? profile)
    {
        if (_specOptions.Urls.Count == 0)
        {
            throw new InvalidOperationException("No HSDS specification URLs are configured under Specification:Urls.");
        }

        var requested = string.IsNullOrWhiteSpace(profile)
            ? _specOptions.DefaultProfileVersion
            : profile.Trim();

        if (!string.IsNullOrWhiteSpace(requested))
        {
            foreach (var (key, url) in _specOptions.Urls)
            {
                if (string.Equals(key, requested, StringComparison.OrdinalIgnoreCase))
                {
                    return (key, url);
                }
            }

            foreach (var (canonical, aliases) in _specOptions.ProfileVersionMappings)
            {
                if (aliases.Any(a => string.Equals(a, requested, StringComparison.OrdinalIgnoreCase)) &&
                    _specOptions.Urls.TryGetValue(canonical, out var mappedUrl))
                {
                    return (canonical, mappedUrl);
                }
            }
        }

        if (string.IsNullOrWhiteSpace(profile))
        {
            var first = _specOptions.Urls.First();
            return (first.Key, first.Value);
        }

        var known = string.Join(", ", _specOptions.Urls.Keys);
        throw new KeyNotFoundException($"Unknown HSDS profile '{profile}'. Configured profiles: {known}");
    }

    private static Dictionary<string, (JsonNode Schema, string Source)> ExtractSchemaMap(JsonObject spec)
    {
        var map = new Dictionary<string, (JsonNode Schema, string Source)>(StringComparer.OrdinalIgnoreCase);

        var schemasObj = (spec["components"] as JsonObject)?["schemas"] as JsonObject
                         ?? spec["definitions"] as JsonObject;
        if (schemasObj is not null)
        {
            foreach (var (name, node) in schemasObj)
            {
                if (node is not null)
                {
                    map[name] = (node, $"components.schemas.{name}");
                }
            }
        }

        // HSDS-UK 3.0 defines primary entities on GET endpoint responses (e.g. /services/{id}, /organizations/{id})
        if (spec["paths"] is JsonObject pathsObj)
        {
            foreach (var (path, pathNode) in pathsObj)
            {
                var responseSchema = ExtractGet200Schema(pathNode as JsonObject);
                if (responseSchema is null)
                {
                    continue;
                }

                var derivedName = DeriveEntityNameFromPath(path);
                if (!string.IsNullOrWhiteSpace(derivedName) && !map.ContainsKey(derivedName))
                {
                    map[derivedName] = (responseSchema, $"paths.{path}.get.responses.200");
                }
            }
        }

        return map;
    }

    private static string? DeriveEntityNameFromPath(string path)
    {
        var trimmed = path.Trim('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            return "api_details";
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var hasIdParam = segments.Length >= 2 && segments[^1].StartsWith('{') && segments[^1].EndsWith('}');
        var collectionSegment = hasIdParam ? segments[^2] : segments[^1];

        if (hasIdParam)
        {
            return Singularize(collectionSegment);
        }

        return $"{Singularize(collectionSegment)}_list";
    }

    private static string Singularize(string segment)
    {
        if (segment.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && segment.Length > 3)
        {
            return $"{segment[..^3]}y";
        }

        if (segment.EndsWith('s') && segment.Length > 1)
        {
            return segment[..^1];
        }

        return segment;
    }

    private static (string MatchedName, JsonNode? Schema, string ResolvedFrom) FindEntitySchema(
        JsonObject spec,
        Dictionary<string, (JsonNode Schema, string Source)> schemas,
        string requested)
    {
        // 1. Exact match in schemas (components.schemas + derived path entities)
        if (schemas.TryGetValue(requested, out var exact))
        {
            return (requested, exact.Schema, exact.Source);
        }

        // 2. Normalized singular/plural or underscore/hyphen match
        var normalized = NormalizeName(requested);
        var normalizedSingular = NormalizeName(Singularize(requested));
        foreach (var (name, entry) in schemas)
        {
            var candidate = NormalizeName(name);
            var candidateSingular = NormalizeName(Singularize(name));
            if (candidate == normalized ||
                candidate == normalizedSingular ||
                candidateSingular == normalized ||
                candidateSingular == normalizedSingular)
            {
                return (name, entry.Schema, entry.Source);
            }
        }

        // 3. Match nested sub-entity property (e.g. "location" inside service_at_location.properties.location)
        foreach (var (parentName, entry) in schemas)
        {
            if (entry.Schema is JsonObject parentObj &&
                parentObj["properties"] is JsonObject propsObj)
            {
                foreach (var (propName, propSchema) in propsObj)
                {
                    if (propSchema is not JsonObject propObj)
                    {
                        continue;
                    }

                    var propNorm = NormalizeName(propName);
                    if (propNorm == normalized || propNorm == normalizedSingular)
                    {
                        var targetSchema = string.Equals(propObj["type"]?.GetValue<string>(), "array", StringComparison.OrdinalIgnoreCase)
                            ? propObj["items"] ?? propObj
                            : propObj;
                        return (propName, targetSchema, $"{entry.Source}.properties.{propName}");
                    }
                }
            }
        }

        // 4. Fallback: match raw GET path (e.g. "/services/{id}" or "/services")
        if (spec["paths"] is JsonObject pathsObj)
        {
            var targetPath = requested.StartsWith('/') ? requested : $"/{requested}";
            foreach (var (path, pathNode) in pathsObj)
            {
                if (!string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(path.Trim('/'), requested.Trim('/'), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var responseSchema = ExtractGet200Schema(pathNode as JsonObject);
                if (responseSchema is not null)
                {
                    return (path, responseSchema, $"paths.{path}.get.responses.200");
                }
            }
        }

        return (requested, null, string.Empty);
    }

    private async Task<JsonNode> DereferenceRootSchemaAsync(
        JsonObject rootSpec,
        JsonNode schemaNode,
        CancellationToken cancellationToken)
    {
        var current = schemaNode;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var depth = 0; depth < 8; depth++)
        {
            if (current is not JsonObject obj ||
                obj["$ref"] is not JsonValue refVal ||
                refVal.GetValue<string>() is not { Length: > 0 } refString)
            {
                break;
            }

            if (!visited.Add(refString))
            {
                break;
            }

            JsonNode? resolved = null;
            if (refString.StartsWith("#/", StringComparison.Ordinal))
            {
                resolved = ResolveInternalPointer(rootSpec, refString);
            }
            else if (Uri.TryCreate(refString, UriKind.Absolute, out _))
            {
                resolved = await _schemaResolverService.ResolveNodeRefAsync(refString);
                if (resolved is null)
                {
                    // Fallback direct HTTP fetch if ResolveNodeRefAsync returns null
                    var client = _httpClientFactory.CreateClient(nameof(OpenApiValidationService));
                    var json = await client.GetStringAsync(refString, cancellationToken);
                    resolved = JsonNode.Parse(json);
                }
            }

            if (resolved is null)
            {
                break;
            }

            current = resolved;
        }

        return current;
    }

    private async Task<(string MatchedName, JsonNode? Schema, string ResolvedFrom)> FindNestedSubEntityAsync(
        Dictionary<string, (JsonNode Schema, string Source)> schemas,
        string requested,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeName(requested);
        var normalizedSingular = NormalizeName(Singularize(requested));

        foreach (var (_, entry) in schemas)
        {
            if (entry.Schema is not JsonObject entryObj ||
                entryObj["$ref"] is not JsonValue refVal ||
                refVal.GetValue<string>() is not { Length: > 0 } refString ||
                !Uri.TryCreate(refString, UriKind.Absolute, out _))
            {
                continue;
            }

            var resolved = await _schemaResolverService.ResolveNodeRefAsync(refString);
            if (resolved is not JsonObject resolvedObj || resolvedObj["properties"] is not JsonObject propsObj)
            {
                continue;
            }

            foreach (var (propName, propSchema) in propsObj)
            {
                if (propSchema is not JsonObject propObj)
                {
                    continue;
                }

                var propNorm = NormalizeName(propName);
                var propNormSingular = NormalizeName(Singularize(propName));
                if (propNorm == normalized || propNorm == normalizedSingular ||
                    propNormSingular == normalized || propNormSingular == normalizedSingular)
                {
                    var target = string.Equals(propObj["type"]?.GetValue<string>(), "array", StringComparison.OrdinalIgnoreCase)
                        ? propObj["items"] ?? propObj
                        : propObj;
                    return (propName, target, $"{entry.Source}.properties.{propName}");
                }
            }
        }

        return (requested, null, string.Empty);
    }

    private static JsonNode? ResolveInternalPointer(JsonObject root, string pointer)
    {
        var segments = pointer[2..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        JsonNode? current = root;
        foreach (var rawSegment in segments)
        {
            var segment = rawSegment.Replace("~1", "/").Replace("~0", "~");
            if (current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next))
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    private static (List<string> RequiredFields, Dictionary<string, HsdsPropertySummary> Properties) SummarizeEntitySchema(JsonNode schemaNode)
    {
        var requiredSet = new HashSet<string>(StringComparer.Ordinal);
        var properties = new Dictionary<string, HsdsPropertySummary>(StringComparer.Ordinal);

        CollectObjectSchemaFields(schemaNode as JsonObject, requiredSet, properties);

        return (requiredSet.OrderBy(r => r, StringComparer.Ordinal).ToList(), properties);
    }

    private static void CollectObjectSchemaFields(
        JsonObject? schemaObj,
        HashSet<string> requiredSet,
        Dictionary<string, HsdsPropertySummary> properties)
    {
        if (schemaObj is null)
        {
            return;
        }

        if (schemaObj["required"] is JsonArray reqArray)
        {
            foreach (var item in reqArray)
            {
                var name = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    requiredSet.Add(name);
                }
            }
        }

        if (schemaObj["allOf"] is JsonArray allOf)
        {
            foreach (var sub in allOf)
            {
                CollectObjectSchemaFields(sub as JsonObject, requiredSet, properties);
            }
        }

        if (schemaObj["properties"] is JsonObject propsObj)
        {
            foreach (var (propName, propNode) in propsObj)
            {
                if (propNode is not JsonObject propObj)
                {
                    continue;
                }

                var type = DescribePropertyType(propObj);
                var desc = propObj["description"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(desc) && desc.Length > 160)
                {
                    desc = $"{desc[..160]}...";
                }

                properties[propName] = new HsdsPropertySummary
                {
                    Type = type,
                    Required = requiredSet.Contains(propName),
                    Description = desc
                };
            }
        }

        // Ensure required flag is updated if required appeared after properties in allOf
        foreach (var req in requiredSet)
        {
            if (properties.TryGetValue(req, out var existing) && !existing.Required)
            {
                properties[req] = new HsdsPropertySummary
                {
                    Type = existing.Type,
                    Required = true,
                    Description = existing.Description
                };
            }
        }
    }

    private static string DescribePropertyType(JsonObject propObj)
    {
        var typeNode = propObj["type"];
        string baseType = typeNode switch
        {
            JsonValue val => val.GetValue<string>(),
            JsonArray arr => string.Join("|", arr.Select(x => x?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s))),
            _ => propObj["properties"] is not null ? "object" : "any"
        };

        if (string.Equals(baseType, "array", StringComparison.OrdinalIgnoreCase) &&
            propObj["items"] is JsonObject itemsObj)
        {
            var itemType = itemsObj["type"]?.GetValue<string>() ?? (itemsObj["properties"] is not null ? "object" : "any");
            return $"array<{itemType}>";
        }

        var format = propObj["format"]?.GetValue<string>();
        return string.IsNullOrWhiteSpace(format) ? baseType : $"{baseType} ({format})";
    }

    private static JsonNode? ExtractGet200Schema(JsonObject? pathItem)
    {
        var getOp = pathItem?["get"] as JsonObject;
        var responses = getOp?["responses"] as JsonObject;
        var ok = (responses?["200"] ?? responses?["default"]) as JsonObject;
        return ((ok?["content"] as JsonObject)?["application/json"] as JsonObject)?["schema"]
               ?? ok?["schema"];
    }

    private static string NormalizeName(string input) =>
        input.Replace("_", string.Empty, StringComparison.Ordinal)
             .Replace("-", string.Empty, StringComparison.Ordinal)
             .Trim()
             .ToLowerInvariant();

    private string? ResolveMocksDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_mcpOptions.MocksDirectory) && Directory.Exists(_mcpOptions.MocksDirectory))
        {
            return _mcpOptions.MocksDirectory;
        }

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Mocks"),
            Path.Combine(Directory.GetCurrentDirectory(), "Mocks"),
            Path.Combine(Directory.GetCurrentDirectory(), "OpenReferralApi", "Mocks")
        };

        return candidates.FirstOrDefault(Directory.Exists);
    }
}
