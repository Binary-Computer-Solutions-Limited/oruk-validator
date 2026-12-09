using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using OpenReferralApi.Core.Helpers;
using YamlDotNet.Serialization;

namespace OpenReferralApi.Core.Services;

public interface ISourceApiInspector
{
    Task<SourceApiDigest> InspectUrlAsync(
        string url,
        SourceInspectionOptions? options = null,
        CancellationToken cancellationToken = default);

    SourceApiDigest InspectContent(
        string content,
        string? contentType = null,
        string? sourceUrl = null,
        SourceInspectionOptions? options = null);
}

public sealed class SourceInspectionOptions
{
    public int MaxResponseBytes { get; set; } = 512 * 1024;
    public int MaxDepth { get; set; } = 5;
    public int MaxPropertiesPerObject { get; set; } = 40;
    public int MaxArraySampleItems { get; set; } = 5;
    public int MaxSampleValueLength { get; set; } = 80;
    public int MaxEndpoints { get; set; } = 50;
}

public sealed class SourceApiDigest
{
    [JsonPropertyName("sourceUrl")]
    public string? SourceUrl { get; init; }

    [JsonPropertyName("detectedFormat")]
    public string DetectedFormat { get; init; } = "unknown";

    [JsonPropertyName("httpStatus")]
    public int? HttpStatus { get; init; }

    [JsonPropertyName("contentType")]
    public string? ContentType { get; init; }

    [JsonPropertyName("responseTruncated")]
    public bool ResponseTruncated { get; init; }

    [JsonPropertyName("openApiSummary")]
    public SourceOpenApiSummary? OpenApiSummary { get; init; }

    [JsonPropertyName("jsonShape")]
    public JsonShapeNode? JsonShape { get; init; }

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; init; } = [];
}

public sealed class SourceOpenApiSummary
{
    [JsonPropertyName("specVersion")]
    public string? SpecVersion { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("apiVersion")]
    public string? ApiVersion { get; init; }

    [JsonPropertyName("servers")]
    public List<string> Servers { get; init; } = [];

    [JsonPropertyName("endpoints")]
    public List<SourceEndpointSummary> Endpoints { get; init; } = [];

    [JsonPropertyName("schemaNames")]
    public List<string> SchemaNames { get; init; } = [];

    [JsonPropertyName("endpointsTruncated")]
    public bool EndpointsTruncated { get; init; }
}

public sealed class SourceEndpointSummary
{
    [JsonPropertyName("method")]
    public string Method { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;

    [JsonPropertyName("summary")]
    public string? Summary { get; init; }

    [JsonPropertyName("parameters")]
    public List<string> Parameters { get; init; } = [];

    [JsonPropertyName("responseRefOrType")]
    public string? ResponseRefOrType { get; init; }
}

public sealed class JsonShapeNode
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "unknown";

    [JsonPropertyName("nullable")]
    public bool? Nullable { get; set; }

    [JsonPropertyName("sample")]
    public string? Sample { get; set; }

    [JsonPropertyName("arrayLength")]
    public int? ArrayLength { get; set; }

    [JsonPropertyName("items")]
    public JsonShapeNode? Items { get; set; }

    [JsonPropertyName("properties")]
    public Dictionary<string, JsonShapeNode>? Properties { get; set; }

    [JsonPropertyName("truncated")]
    public bool? Truncated { get; set; }
}

public sealed class SourceApiInspector(
    IHttpClientFactory httpClientFactory,
    ILogger<SourceApiInspector> logger) : ISourceApiInspector
{
    private static readonly HashSet<string> HttpMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "get", "post", "put", "delete", "patch", "head", "options"
    };

    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
    private readonly ILogger<SourceApiInspector> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<SourceApiDigest> InspectUrlAsync(
        string url,
        SourceInspectionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SourceInspectionOptions();

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid HTTP/HTTPS URL: '{TextSanitizer.SanitizeUrlForLogging(url)}'", nameof(url));
        }

        var client = _httpClientFactory.CreateClient(nameof(OpenApiValidationService));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/yaml", 0.9));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.5));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var contentType = response.Content.Headers.ContentType?.MediaType;

        var (content, truncated) = await ReadBoundedStringAsync(response.Content, options.MaxResponseBytes, cancellationToken);

        var digest = InspectContent(content, contentType, url, options);
        var warnings = new List<string>(digest.Warnings);

        if (!response.IsSuccessStatusCode)
        {
            warnings.Insert(0, $"Upstream returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        if (truncated)
        {
            warnings.Add($"Response exceeded {options.MaxResponseBytes} bytes and was truncated before inspection.");
        }

        return new SourceApiDigest
        {
            SourceUrl = url,
            DetectedFormat = digest.DetectedFormat,
            HttpStatus = (int)response.StatusCode,
            ContentType = contentType,
            ResponseTruncated = truncated,
            OpenApiSummary = digest.OpenApiSummary,
            JsonShape = digest.JsonShape,
            Warnings = warnings
        };
    }

    public SourceApiDigest InspectContent(
        string content,
        string? contentType = null,
        string? sourceUrl = null,
        SourceInspectionOptions? options = null)
    {
        options ??= new SourceInspectionOptions();

        if (string.IsNullOrWhiteSpace(content))
        {
            return new SourceApiDigest
            {
                SourceUrl = sourceUrl,
                ContentType = contentType,
                DetectedFormat = "empty",
                Warnings = ["Response body was empty."]
            };
        }

        var trimmed = content.TrimStart();
        JsonNode? parsed = null;
        string? detectedSourceKind = null;

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                parsed = JsonNode.Parse(trimmed);
                detectedSourceKind = "json";
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "Failed to parse content from {Url} as JSON", TextSanitizer.SanitizeUrlForLogging(sourceUrl ?? string.Empty));
                return new SourceApiDigest
                {
                    SourceUrl = sourceUrl,
                    ContentType = contentType,
                    DetectedFormat = "invalid-json",
                    Warnings = [$"Content looks like JSON but failed to parse: {ex.Message}"]
                };
            }
        }
        else if (LooksLikeYaml(trimmed, contentType))
        {
            parsed = TryParseYamlAsJsonNode(trimmed);
            if (parsed is not null)
            {
                detectedSourceKind = "yaml";
            }
        }

        if (parsed is JsonObject obj && IsOpenApiDocument(obj))
        {
            return new SourceApiDigest
            {
                SourceUrl = sourceUrl,
                ContentType = contentType,
                DetectedFormat = $"openapi-{detectedSourceKind}",
                OpenApiSummary = SummarizeOpenApi(obj, options)
            };
        }

        if (parsed is not null)
        {
            return new SourceApiDigest
            {
                SourceUrl = sourceUrl,
                ContentType = contentType,
                DetectedFormat = detectedSourceKind ?? "json",
                JsonShape = InferJsonShape(parsed, depth: 0, options)
            };
        }

        return new SourceApiDigest
        {
            SourceUrl = sourceUrl,
            ContentType = contentType,
            DetectedFormat = "unsupported",
            Warnings = [$"Could not parse response (content-type: '{contentType ?? "unknown"}') as JSON or OpenAPI YAML."]
        };
    }

    private static async Task<(string Content, bool Truncated)> ReadBoundedStringAsync(
        HttpContent httpContent,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await httpContent.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[Math.Min(maxBytes + 1, 8192)];
        using var ms = new MemoryStream();
        var totalRead = 0;
        var truncated = false;

        while (true)
        {
            var remaining = (maxBytes + 1) - totalRead;
            if (remaining <= 0)
            {
                truncated = true;
                break;
            }

            var toRead = Math.Min(buffer.Length, remaining);
            var bytesRead = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
            if (bytesRead == 0)
            {
                break;
            }

            if (totalRead + bytesRead > maxBytes)
            {
                var allowed = maxBytes - totalRead;
                if (allowed > 0)
                {
                    ms.Write(buffer, 0, allowed);
                }

                truncated = true;
                break;
            }

            ms.Write(buffer, 0, bytesRead);
            totalRead += bytesRead;
        }

        return (Encoding.UTF8.GetString(ms.ToArray()), truncated);
    }

    private static bool LooksLikeYaml(string trimmed, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) &&
            (contentType.Contains("yaml", StringComparison.OrdinalIgnoreCase) ||
             contentType.Contains("yml", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return trimmed.StartsWith("openapi:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("swagger:", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("---", StringComparison.Ordinal);
    }

    private JsonNode? TryParseYamlAsJsonNode(string yamlContent)
    {
        try
        {
            var deserializer = new DeserializerBuilder().Build();
            var yamlObject = deserializer.Deserialize<object>(yamlContent);
            if (yamlObject is null)
            {
                return null;
            }

            var jsonSerializer = new SerializerBuilder().JsonCompatible().Build();
            var json = jsonSerializer.Serialize(yamlObject);
            return JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to parse content as YAML");
            return null;
        }
    }

    private static bool IsOpenApiDocument(JsonObject obj) =>
        (obj.ContainsKey("openapi") || obj.ContainsKey("swagger")) && obj.ContainsKey("paths");

    private static SourceOpenApiSummary SummarizeOpenApi(JsonObject spec, SourceInspectionOptions options)
    {
        var specVersion = spec["openapi"]?.GetValue<string>() ?? spec["swagger"]?.GetValue<string>();
        var info = spec["info"] as JsonObject;
        var title = info?["title"]?.GetValue<string>();
        var apiVersion = info?["version"]?.GetValue<string>();

        var servers = new List<string>();
        if (spec["servers"] is JsonArray serverArray)
        {
            foreach (var s in serverArray)
            {
                var serverUrl = (s as JsonObject)?["url"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(serverUrl))
                {
                    servers.Add(serverUrl);
                }
            }
        }

        var endpoints = new List<SourceEndpointSummary>();
        var endpointsTruncated = false;

        if (spec["paths"] is JsonObject pathsObj)
        {
            foreach (var (path, pathItemNode) in pathsObj)
            {
                if (pathItemNode is not JsonObject pathItem)
                {
                    continue;
                }

                foreach (var (methodKey, opNode) in pathItem)
                {
                    if (!HttpMethods.Contains(methodKey) || opNode is not JsonObject opObj)
                    {
                        continue;
                    }

                    if (endpoints.Count >= options.MaxEndpoints)
                    {
                        endpointsTruncated = true;
                        break;
                    }

                    var parameters = new List<string>();
                    if (opObj["parameters"] is JsonArray paramArray)
                    {
                        foreach (var p in paramArray)
                        {
                            if (p is JsonObject pObj)
                            {
                                var name = pObj["name"]?.GetValue<string>();
                                var loc = pObj["in"]?.GetValue<string>();
                                if (!string.IsNullOrWhiteSpace(name))
                                {
                                    parameters.Add(string.IsNullOrWhiteSpace(loc) ? name : $"{name} ({loc})");
                                }
                            }
                        }
                    }

                    endpoints.Add(new SourceEndpointSummary
                    {
                        Method = methodKey.ToUpperInvariant(),
                        Path = path,
                        Summary = opObj["summary"]?.GetValue<string>() ?? opObj["operationId"]?.GetValue<string>(),
                        Parameters = parameters,
                        ResponseRefOrType = ExtractPrimaryResponseSummary(opObj)
                    });
                }

                if (endpointsTruncated)
                {
                    break;
                }
            }
        }

        var schemaNames = new List<string>();
        var schemasObj = (spec["components"] as JsonObject)?["schemas"] as JsonObject
                         ?? spec["definitions"] as JsonObject;
        if (schemasObj is not null)
        {
            foreach (var (name, _) in schemasObj)
            {
                schemaNames.Add(name);
            }
        }

        return new SourceOpenApiSummary
        {
            SpecVersion = specVersion,
            Title = title,
            ApiVersion = apiVersion,
            Servers = servers,
            Endpoints = endpoints,
            SchemaNames = schemaNames,
            EndpointsTruncated = endpointsTruncated
        };
    }

    private static string? ExtractPrimaryResponseSummary(JsonObject operation)
    {
        if (operation["responses"] is not JsonObject responses)
        {
            return null;
        }

        var okResponse = (responses["200"] ?? responses["201"] ?? responses["default"]) as JsonObject;
        if (okResponse is null)
        {
            return null;
        }

        var schema = ((okResponse["content"] as JsonObject)?["application/json"] as JsonObject)?["schema"] as JsonObject
                     ?? okResponse["schema"] as JsonObject;
        if (schema is null)
        {
            return null;
        }

        if (schema["$ref"] is JsonValue refVal)
        {
            return refVal.GetValue<string>();
        }

        var type = schema["type"]?.GetValue<string>();
        if (string.Equals(type, "array", StringComparison.OrdinalIgnoreCase))
        {
            var itemRef = (schema["items"] as JsonObject)?["$ref"]?.GetValue<string>();
            var itemType = (schema["items"] as JsonObject)?["type"]?.GetValue<string>();
            return $"array<{itemRef ?? itemType ?? "object"}>";
        }

        return type;
    }

    private static JsonShapeNode InferJsonShape(JsonNode? node, int depth, SourceInspectionOptions options)
    {
        if (node is null)
        {
            return new JsonShapeNode { Type = "null", Nullable = true };
        }

        if (depth >= options.MaxDepth)
        {
            return new JsonShapeNode
            {
                Type = node switch
                {
                    JsonObject => "object",
                    JsonArray => "array",
                    _ => InferPrimitiveType(node)
                },
                Truncated = true
            };
        }

        switch (node)
        {
            case JsonObject obj:
                var props = new Dictionary<string, JsonShapeNode>(StringComparer.Ordinal);
                var truncated = false;
                foreach (var (key, value) in obj)
                {
                    if (props.Count >= options.MaxPropertiesPerObject)
                    {
                        truncated = true;
                        break;
                    }

                    props[key] = InferJsonShape(value, depth + 1, options);
                }

                return new JsonShapeNode
                {
                    Type = "object",
                    Properties = props,
                    Truncated = truncated ? true : null
                };

            case JsonArray arr:
                JsonShapeNode? mergedItems = null;
                var sampleCount = Math.Min(arr.Count, options.MaxArraySampleItems);
                for (var i = 0; i < sampleCount; i++)
                {
                    var itemShape = InferJsonShape(arr[i], depth + 1, options);
                    mergedItems = mergedItems is null ? itemShape : MergeShapes(mergedItems, itemShape, options);
                }

                return new JsonShapeNode
                {
                    Type = "array",
                    ArrayLength = arr.Count,
                    Items = mergedItems
                };

            default:
                var primitiveType = InferPrimitiveType(node);
                var sample = FormatSample(node, options.MaxSampleValueLength);
                return new JsonShapeNode
                {
                    Type = primitiveType,
                    Sample = sample
                };
        }
    }

    private static JsonShapeNode MergeShapes(JsonShapeNode a, JsonShapeNode b, SourceInspectionOptions options)
    {
        if (a.Type == "null")
        {
            b.Nullable = true;
            return b;
        }

        if (b.Type == "null")
        {
            a.Nullable = true;
            return a;
        }

        if (a.Type == "object" && b.Type == "object")
        {
            a.Properties ??= new Dictionary<string, JsonShapeNode>(StringComparer.Ordinal);
            if (b.Properties is not null)
            {
                foreach (var (key, bProp) in b.Properties)
                {
                    if (a.Properties.TryGetValue(key, out var aProp))
                    {
                        a.Properties[key] = MergeShapes(aProp, bProp, options);
                    }
                    else if (a.Properties.Count < options.MaxPropertiesPerObject)
                    {
                        bProp.Nullable = true;
                        a.Properties[key] = bProp;
                    }
                    else
                    {
                        a.Truncated = true;
                    }
                }
            }

            return a;
        }

        if (a.Type != b.Type)
        {
            if (IsNumericType(a.Type) && IsNumericType(b.Type))
            {
                a.Type = "number";
            }
            else if (!a.Type.Contains(b.Type, StringComparison.Ordinal))
            {
                a.Type = $"{a.Type}|{b.Type}";
            }
        }

        a.Nullable = (a.Nullable == true || b.Nullable == true) ? true : null;
        a.Sample ??= b.Sample;
        return a;
    }

    private static bool IsNumericType(string type) => type is "integer" or "number";

    private static string InferPrimitiveType(JsonNode node)
    {
        var element = node.GetValueKind();
        return element switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => node.ToJsonString().Contains('.') ? "number" : "integer",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null or JsonValueKind.Undefined => "null",
            _ => "unknown"
        };
    }

    private static string FormatSample(JsonNode node, int maxLength)
    {
        var raw = node.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : node.ToJsonString();

        return raw.Length <= maxLength ? raw : $"{raw[..maxLength]}...";
    }
}
