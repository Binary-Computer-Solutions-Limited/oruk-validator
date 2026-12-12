using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OpenReferralApi.Core.Models.Configuration;
using OpenReferralApi.Core.Models.Endpoints;
using OpenReferralApi.Core.Models.Validation;
using OpenReferralApi.Core.Services;
using OpenReferralApi.Mcp.Core.Configuration;
using OpenReferralApi.Mcp.Core.Models;
using OpenReferralApi.Mcp.Core.Services;
using OpenReferralApi.Mcp.Core.Tools;

namespace OpenReferralApi.Mcp.Tests;

[TestFixture]
public class ValidationToolsTests
{
    private Mock<IProfileDiscoveryService> _discoveryMock = null!;
    private Mock<IOpenApiValidationService> _validationMock = null!;
    private Mock<IEndpointTestingService> _endpointTestingMock = null!;
    private Mock<IHsdsComplianceService> _complianceMock = null!;
    private Mock<IJsonValidatorService> _jsonValidatorMock = null!;
    private Mock<ISchemaResolverService> _schemaResolverMock = null!;
    private Mock<IHsdsSchemaCatalogService> _catalogMock = null!;
    private Mock<IHttpClientFactory> _httpClientFactoryMock = null!;

    [SetUp]
    public void SetUp()
    {
        _discoveryMock = new Mock<IProfileDiscoveryService>();
        _validationMock = new Mock<IOpenApiValidationService>();
        _endpointTestingMock = new Mock<IEndpointTestingService>();
        _complianceMock = new Mock<IHsdsComplianceService>();
        _jsonValidatorMock = new Mock<IJsonValidatorService>();
        _schemaResolverMock = new Mock<ISchemaResolverService>();
        _catalogMock = new Mock<IHsdsSchemaCatalogService>();
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
    }

    private ValidationTools CreateTools(IJsonValidatorService? realJsonValidator = null, int maxErrorClusters = 25) =>
        new(
            _discoveryMock.Object,
            _validationMock.Object,
            _endpointTestingMock.Object,
            _complianceMock.Object,
            realJsonValidator ?? _jsonValidatorMock.Object,
            _schemaResolverMock.Object,
            _catalogMock.Object,
            _httpClientFactoryMock.Object,
            Options.Create(new OpenApiValidationServerOptions()),
            Options.Create(new OpenReferralMcpOptions { MaxErrorClusters = maxErrorClusters }),
            NullLogger<ValidationTools>.Instance);

    [Test]
    public async Task DiscoverFeedAsync_ReturnsCompactDiscoveryResult()
    {
        _discoveryMock
            .Setup(s => s.DiscoverFromBaseUrlAsync(null, "https://feed.example.org", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProfileDiscoveryResult
            {
                HsdsProfileVersion = "HSDS-UK-3.0",
                HsdsProfileSchemaUrl = "https://openreferraluk.org/specifications/3.0/openapi.json",
                HsdsProfileReason = "Detected from root version",
                OpenApiSchemaUrl = "https://feed.example.org/openapi.json",
                OpenApiSchema = new JsonObject(),
                UsedDefaultProfile = false
            });

        var result = await CreateTools().DiscoverFeedAsync("https://feed.example.org");

        Assert.That(result.HsdsProfileVersion, Is.EqualTo("HSDS-UK-3.0"));
        Assert.That(result.FeedOpenApiDiscovered, Is.True);
        Assert.That(result.UsedDefaultProfile, Is.False);
    }

    [Test]
    public async Task ValidateFeedAsync_DeduplicatesAndCapsErrorClusters()
    {
        var ep = new EndpointTestResult
        {
            Method = "GET",
            Path = "/services",
            IsTested = true,
            Status = EndpointTestStatus.FailedValidation,
            ValidationErrors =
            [
                new ValidationError { Path = "$.content[].name", ErrorCode = "REQUIRED", Message = "Missing required property 'name'", Severity = "Error", RecordId = "svc-1" },
                new ValidationError { Path = "$.content[].name", ErrorCode = "REQUIRED", Message = "Missing required property 'name'", Severity = "Error", RecordId = "svc-2" },
                new ValidationError { Path = "$.content[].url", ErrorCode = "FORMAT", Message = "Invalid URI", Severity = "Error", RecordId = "svc-3" },
                new ValidationError { Path = "$.content[].extra", ErrorCode = "ADDITIONAL_PROPERTY", Message = "Additional property", Severity = "Warning", RecordId = "svc-4" }
            ]
        };

        _validationMock
            .Setup(s => s.ValidateOpenApiSpecificationAsync(It.IsAny<OpenApiValidationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OpenApiValidationResult
            {
                IsValid = false,
                Metadata = new CommonValidationMetadata { Profile = "HSDS-UK-3.0" },
                EndpointTests = [ep],
                Duration = TimeSpan.FromMilliseconds(150)
            });

        var result = await CreateTools(maxErrorClusters: 2).ValidateFeedAsync("https://feed.example.org");

        Assert.That(result.IsValid, Is.False);
        Assert.That(result.ProfileVersion, Is.EqualTo("HSDS-UK-3.0"));
        Assert.That(result.TotalErrors, Is.EqualTo(3));
        Assert.That(result.TotalWarnings, Is.EqualTo(1));
        Assert.That(result.ErrorClustersTruncated, Is.True);
        Assert.That(result.ErrorClusters, Has.Count.EqualTo(2));
        Assert.That(result.ErrorClusters[0].Occurrences, Is.EqualTo(2));
        Assert.That(result.ErrorClusters[0].SampleRecordIds, Is.EquivalentTo(new[] { "svc-1", "svc-2" }));
    }

    [Test]
    public async Task TestEndpointAsync_FiltersSpecToSinglePath()
    {
        var fullSpec = JsonNode.Parse("""
        {
          "openapi": "3.0.3",
          "paths": {
            "/services": { "get": { "responses": { "200": { "description": "OK" } } } },
            "/organizations": { "get": { "responses": { "200": { "description": "OK" } } } }
          }
        }
        """)!.AsObject();

        _catalogMock
            .Setup(c => c.GetResolvedProfileSpecAsync("HSDS-UK-3.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(fullSpec);

        JsonObject? capturedSpec = null;
        _endpointTestingMock
            .Setup(e => e.TestEndpointsAsync(
                It.IsAny<JsonObject>(),
                "https://feed.example.org",
                It.IsAny<OpenApiValidationOptions>(),
                null,
                It.IsAny<CancellationToken>()))
            .Callback<JsonObject, string, OpenApiValidationOptions, DataSourceAuthentication?, CancellationToken>(
                (spec, _, _, _, _) => capturedSpec = spec)
            .ReturnsAsync(
            [
                new EndpointTestResult
                {
                    Method = "GET",
                    Path = "/services",
                    IsTested = true,
                    Status = EndpointTestStatus.PassedValidation
                }
            ]);

        var result = await CreateTools().TestEndpointAsync("https://feed.example.org", "services", "HSDS-UK-3.0");

        Assert.That(result.IsValid, Is.True);
        Assert.That(capturedSpec, Is.Not.Null);
        var paths = capturedSpec!["paths"]!.AsObject();
        Assert.That(paths.ContainsKey("/services"), Is.True);
        Assert.That(paths.ContainsKey("/organizations"), Is.False);
    }

    [Test]
    public async Task ValidatePayloadAsync_WithRealJsonValidator_DetectsPassAndFailure()
    {
        var realValidator = new JsonValidatorService(
            NullLogger<JsonValidatorService>.Instance,
            _httpClientFactoryMock.Object,
            new PathParsingService(NullLogger<PathParsingService>.Instance, new HttpClient()),
            new RequestProcessingService(NullLogger<RequestProcessingService>.Instance),
            _schemaResolverMock.Object);

        const string schema = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["id", "name"],
          "properties": {
            "id": { "type": "string" },
            "name": { "type": "string" }
          }
        }
        """;

        var tools = CreateTools(realJsonValidator: realValidator);

        var passResult = await tools.ValidatePayloadAsync(
            payloadJson: """{"id":"svc-1","name":"Community Support"}""",
            schemaJson: schema);

        Assert.That(passResult.IsValid, Is.True);
        Assert.That(passResult.ErrorCount, Is.EqualTo(0));

        var failResult = await tools.ValidatePayloadAsync(
            payloadJson: """{"id":123}""",
            schemaJson: schema);

        Assert.That(failResult.IsValid, Is.False);
        Assert.That(failResult.ErrorCount, Is.GreaterThan(0));
    }

    [Test]
    public async Task ValidatePayloadAsync_LooksUpEntitySchemaFromCatalog()
    {
        _catalogMock
            .Setup(c => c.GetEntitySchemaAsync("HSDS-UK-3.0", "service", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HsdsEntitySchemaResult
            {
                Profile = "HSDS-UK-3.0",
                Entity = "service",
                ResolvedFrom = "components.schemas.service",
                SchemaJson = """{"type":"object","required":["id"],"properties":{"id":{"type":"string"}}}""",
                Truncated = false
            });

        _jsonValidatorMock
            .Setup(v => v.ValidateAsync(It.IsAny<ValidationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ValidationResult { IsValid = true, Errors = [] });

        var result = await CreateTools().ValidatePayloadAsync(
            payloadJson: """{"id":"1"}""",
            entity: "service",
            profile: "HSDS-UK-3.0");

        Assert.That(result.IsValid, Is.True);
        Assert.That(result.ProfileVersion, Is.EqualTo("HSDS-UK-3.0"));
        Assert.That(result.Entity, Is.EqualTo("service"));
    }
}
