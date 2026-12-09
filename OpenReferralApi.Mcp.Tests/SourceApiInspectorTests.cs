using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using OpenReferralApi.Core.Services;

namespace OpenReferralApi.Mcp.Tests;

[TestFixture]
public class SourceApiInspectorTests
{
    private static SourceApiInspector CreateInspector(HttpMessageHandler? handler = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        if (handler is not null)
        {
            factory.Setup(f => f.CreateClient(It.IsAny<string>()))
                .Returns(new HttpClient(handler));
        }

        return new SourceApiInspector(factory.Object, NullLogger<SourceApiInspector>.Instance);
    }

    [Test]
    public void InspectContent_JsonArray_MergesOptionalAndNullableFields()
    {
        var inspector = CreateInspector();
        const string json = """
        [
          { "id": 1, "name": "Food Bank", "postcode": "SW1A 1AA" },
          { "id": 2, "name": null, "postcode": "E1 6AN", "phone": "020 7946 0000" }
        ]
        """;

        var digest = inspector.InspectContent(json, "application/json");

        Assert.That(digest.DetectedFormat, Is.EqualTo("json"));
        Assert.That(digest.JsonShape, Is.Not.Null);
        Assert.That(digest.JsonShape!.Type, Is.EqualTo("array"));
        Assert.That(digest.JsonShape.ArrayLength, Is.EqualTo(2));

        var props = digest.JsonShape.Items!.Properties!;
        Assert.That(props["id"].Type, Is.EqualTo("integer"));
        Assert.That(props["name"].Type, Is.EqualTo("string"));
        Assert.That(props["name"].Nullable, Is.True);
        Assert.That(props["phone"].Nullable, Is.True);
        Assert.That(props["postcode"].Sample, Is.EqualTo("SW1A 1AA"));
    }

    [Test]
    public void InspectContent_OpenApiYaml_ExtractsEndpointsAndSchemas()
    {
        var inspector = CreateInspector();
        const string yaml = """
        openapi: 3.0.3
        info:
          title: Council Directory API
          version: "1.2"
        servers:
          - url: https://council.example.gov.uk/api
        paths:
          /entries:
            get:
              summary: List directory entries
              parameters:
                - name: page
                  in: query
              responses:
                "200":
                  description: OK
                  content:
                    application/json:
                      schema:
                        type: array
                        items:
                          $ref: "#/components/schemas/DirectoryEntry"
        components:
          schemas:
            DirectoryEntry:
              type: object
        """;

        var digest = inspector.InspectContent(yaml, "application/yaml");

        Assert.That(digest.DetectedFormat, Is.EqualTo("openapi-yaml"));
        Assert.That(digest.OpenApiSummary, Is.Not.Null);
        Assert.That(digest.OpenApiSummary!.Title, Is.EqualTo("Council Directory API"));
        Assert.That(digest.OpenApiSummary.Servers, Contains.Item("https://council.example.gov.uk/api"));
        Assert.That(digest.OpenApiSummary.Endpoints, Has.Count.EqualTo(1));
        Assert.That(digest.OpenApiSummary.Endpoints[0].Method, Is.EqualTo("GET"));
        Assert.That(digest.OpenApiSummary.Endpoints[0].Path, Is.EqualTo("/entries"));
        Assert.That(digest.OpenApiSummary.Endpoints[0].Parameters, Contains.Item("page (query)"));
        Assert.That(digest.OpenApiSummary.Endpoints[0].ResponseRefOrType, Is.EqualTo("array<#/components/schemas/DirectoryEntry>"));
        Assert.That(digest.OpenApiSummary.SchemaNames, Contains.Item("DirectoryEntry"));
    }

    [Test]
    public void InspectContent_RespectsMaxDepthAndMaxProperties()
    {
        var inspector = CreateInspector();
        const string json = """
        {
          "a": { "b": { "c": "deep" } },
          "p1": 1, "p2": 2, "p3": 3, "p4": 4
        }
        """;

        var digest = inspector.InspectContent(
            json,
            options: new SourceInspectionOptions { MaxDepth = 2, MaxPropertiesPerObject = 2 });

        Assert.That(digest.JsonShape!.Truncated, Is.True);
        Assert.That(digest.JsonShape.Properties!, Has.Count.EqualTo(2));
        Assert.That(digest.JsonShape.Properties["a"].Properties!["b"].Truncated, Is.True);
    }

    [Test]
    public async Task InspectUrlAsync_FetchesAndEnforcesResponseTruncation()
    {
        var largeBody = $"{{\"items\":[{string.Join(',', Enumerable.Range(1, 50).Select(i => $"{{\"id\":{i}}}"))}]}}";
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(largeBody, Encoding.UTF8, "application/json")
            });

        var inspector = CreateInspector(handlerMock.Object);
        var digest = await inspector.InspectUrlAsync(
            "https://example.org/api/items",
            new SourceInspectionOptions { MaxResponseBytes = 64 });

        Assert.That(digest.HttpStatus, Is.EqualTo(200));
        Assert.That(digest.ResponseTruncated, Is.True);
        Assert.That(digest.Warnings, Has.Some.Contains("truncated"));
    }

    [Test]
    public void InspectUrlAsync_RejectsNonHttpScheme()
    {
        var inspector = CreateInspector();

        Assert.ThrowsAsync<ArgumentException>(() => inspector.InspectUrlAsync("file:///etc/passwd"));
        Assert.ThrowsAsync<ArgumentException>(() => inspector.InspectUrlAsync("not-a-url"));
    }
}
