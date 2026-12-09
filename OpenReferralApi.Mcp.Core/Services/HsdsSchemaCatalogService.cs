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

    Task<HsdsEntitySchemaResult> GetEntitySchemaAsync(string? profile, string entity, CancellationToken cancellationToken = default);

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

    public async Task<HsdsEntitySchemaResult> GetEntitySchemaAsync(string? profile, string entity, CancellationToken cancellationToken = default)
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
            var available = string.Join(", ", schemas.Keys.Take(20));
            throw new KeyNotFoundException($"Entity schema '{entity}' was not found in profile '{resolvedProfile}'. Available schemas: {available}");
        }

        var rawJson = schemaNode.ToJsonString(CompactJsonOptions);
        var maxChars = _mcpOptions.MaxResourceCharacters;
        var truncated = maxChars > 0 && rawJson.Length > maxChars;
        var outputJson = truncated ? rawJson[..maxChars] : rawJson;

        return new HsdsEntitySchemaResult
        {
            Profile = resolvedProfile,
            Entity = matchedName,
            ResolvedFrom = resolvedFrom,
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

    private static Dictionary<string, JsonNode> ExtractSchemaMap(JsonObject spec)
    {
        var map = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);

        var schemasObj = (spec["components"] as JsonObject)?["schemas"] as JsonObject
                         ?? spec["definitions"] as JsonObject;
        if (schemasObj is not null)
        {
            foreach (var (name, node) in schemasObj)
            {
                if (node is not null)
                {
                    map[name] = node;
                }
            }
        }

        return map;
    }

    private static (string MatchedName, JsonNode? Schema, string ResolvedFrom) FindEntitySchema(
        JsonObject spec,
        Dictionary<string, JsonNode> schemas,
        string requested)
    {
        // 1. Exact match in components.schemas / definitions
        if (schemas.TryGetValue(requested, out var exact))
        {
            return (requested, exact, $"components.schemas.{requested}");
        }

        // 2. Normalized singular/plural or underscore/hyphen match
        var normalized = NormalizeName(requested);
        foreach (var (name, node) in schemas)
        {
            var candidate = NormalizeName(name);
            if (candidate == normalized ||
                candidate == normalized.TrimEnd('s') ||
                candidate.TrimEnd('s') == normalized)
            {
                return (name, node, $"components.schemas.{name}");
            }
        }

        // 3. Fallback: match GET path response schema (e.g. "/services/{id}" or "/services")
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
