using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using OpenReferralApi.Core.Models.Configuration;
using OpenReferralApi.Core.Services;
using OpenReferralApi.Mcp.Core.Configuration;
using OpenReferralApi.Mcp.Core.Services;

namespace OpenReferralApi.Mcp.Tests;

[TestFixture]
public class HsdsSchemaCatalogServiceTests
{
    private const string SampleSpecJson = """
    {
      "openapi": "3.0.3",
      "info": { "title": "HSDS-UK", "version": "3.0" },
      "paths": {
        "/services": {
          "get": {
            "responses": {
              "200": {
                "description": "OK",
                "content": {
                  "application/json": {
                    "schema": { "type": "object", "properties": { "content": { "type": "array" } } }
                  }
                }
              }
            }
          }
        }
      },
      "components": {
        "schemas": {
          "service": {
            "type": "object",
            "required": ["id", "name"],
            "properties": {
              "id": { "type": "string" },
              "name": { "type": "string" }
            }
          },
          "organization": {
            "type": "object",
            "required": ["id", "name"]
          }
        }
      }
    }
    """;

    private static HsdsSchemaCatalogService CreateCatalog(string? mocksDir = null, string? specJson = null)
    {
        var responseJson = specJson ?? SampleSpecJson;
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(handlerMock.Object));

        var resolver = new Mock<ISchemaResolverService>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DataSourceAuthentication?>()))
            .ReturnsAsync((string schema, string? _, DataSourceAuthentication? _) => schema);

        var specOptions = Options.Create(new SpecificationOptions
        {
            DefaultProfileVersion = "HSDS-UK-3.0",
            Urls = new Dictionary<string, string>
            {
                ["HSDS-UK-1.0"] = "https://openreferraluk.org/specifications/1.0/openapi.json",
                ["HSDS-UK-3.0"] = "https://openreferraluk.org/specifications/3.0/openapi.json"
            },
            ProfileVersionMappings = new Dictionary<string, string[]>
            {
                ["HSDS-UK-3.0"] = ["V3"]
            }
        });

        var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 * 1024 * 1024 });

        return new HsdsSchemaCatalogService(
            httpFactory.Object,
            resolver.Object,
            cache,
            specOptions,
            Options.Create(new OpenApiValidationServerOptions()),
            Options.Create(new OpenReferralMcpOptions { MocksDirectory = mocksDir }),
            NullLogger<HsdsSchemaCatalogService>.Instance);
    }

    [Test]
    public void ListProfiles_ReturnsConfiguredProfilesWithDefaultFlag()
    {
        var profiles = CreateCatalog().ListProfiles();

        Assert.That(profiles, Has.Count.EqualTo(2));
        Assert.That(profiles.Single(p => p.Profile == "HSDS-UK-3.0").IsDefault, Is.True);
        Assert.That(profiles.Single(p => p.Profile == "HSDS-UK-1.0").IsDefault, Is.False);
    }

    [Test]
    public async Task ListEntitiesAsync_ReturnsSchemasAndEndpoints()
    {
        var result = await CreateCatalog().ListEntitiesAsync("V3");

        Assert.That(result.Profile, Is.EqualTo("HSDS-UK-3.0"));
        Assert.That(result.Entities, Is.EquivalentTo(new[] { "organization", "service", "service_list" }));
        Assert.That(result.Endpoints, Contains.Item("GET /services"));
    }

    [Test]
    public async Task GetEntitySchemaAsync_ResolvesPathBasedHsds3EntitiesAndCompactSummary()
    {
        const string hsds3StyleSpec = """
        {
          "openapi": "3.0.3",
          "paths": {
            "/services/{id}": {
              "get": {
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": {
                          "type": "object",
                          "required": ["id", "name", "status"],
                          "properties": {
                            "id": { "type": "string", "description": "Unique identifier" },
                            "name": { "type": "string" },
                            "status": { "type": "string" }
                          }
                        }
                      }
                    }
                  }
                }
              }
            },
            "/service_at_locations/{id}": {
              "get": {
                "responses": {
                  "200": {
                    "content": {
                      "application/json": {
                        "schema": {
                          "type": "object",
                          "properties": {
                            "location": {
                              "type": "object",
                              "required": ["id", "location_type"],
                              "properties": {
                                "id": { "type": "string" },
                                "location_type": { "type": "string" }
                              }
                            }
                          }
                        }
                      }
                    }
                  }
                }
              }
            }
          },
          "components": { "schemas": { "Page": { "type": "object" } } }
        }
        """;

        var catalog = CreateCatalog(specJson: hsds3StyleSpec);

        var serviceCompact = await catalog.GetEntitySchemaAsync("HSDS-UK-3.0", "service", includeFullSchema: false);
        Assert.That(serviceCompact.Entity, Is.EqualTo("service"));
        Assert.That(serviceCompact.RequiredFields, Is.EquivalentTo(new[] { "id", "name", "status" }));
        Assert.That(serviceCompact.Properties["id"].Required, Is.True);
        Assert.That(serviceCompact.SchemaJson, Is.Null);

        var nestedLocation = await catalog.GetEntitySchemaAsync("HSDS-UK-3.0", "location", includeFullSchema: false);
        Assert.That(nestedLocation.Entity, Is.EqualTo("location"));
        Assert.That(nestedLocation.RequiredFields, Is.EquivalentTo(new[] { "id", "location_type" }));
    }

    [Test]
    public async Task GetEntitySchemaAsync_ResolvesExactAndPluralAliases()
    {
        var catalog = CreateCatalog();

        var exact = await catalog.GetEntitySchemaAsync("HSDS-UK-3.0", "service");
        var plural = await catalog.GetEntitySchemaAsync("HSDS-UK-3.0", "services");

        Assert.That(exact.Entity, Is.EqualTo("service"));
        Assert.That(exact.SchemaJson, Does.Contain("\"required\":[\"id\",\"name\"]"));
        Assert.That(plural.Entity, Is.EqualTo("service"));
    }

    [Test]
    public async Task GetMockExampleAsync_LoadsFixtureAndBlocksTraversal()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"oruk-mcp-mocks-{Guid.NewGuid():N}");
        var variantDir = Path.Combine(tempDir, "V3.0-UK-Default");
        Directory.CreateDirectory(variantDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(variantDir, "service_full.json"), """{"id":"1"}""");
            var catalog = CreateCatalog(tempDir);

            var content = await catalog.GetMockExampleAsync("V3.0-UK-Default", "service_full");
            Assert.That(content, Is.EqualTo("""{"id":"1"}"""));

            var list = catalog.ListMockExamples();
            Assert.That(list, Contains.Item("V3.0-UK-Default/service_full.json"));

            Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                catalog.GetMockExampleAsync("..", "appsettings.json"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
