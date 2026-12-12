using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using OpenReferralApi.Mcp.Core.Services;

namespace OpenReferralApi.Mcp.Core.Resources;

[McpServerResourceType]
public sealed class HsdsSchemaResources(IHsdsSchemaCatalogService catalogService)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly IHsdsSchemaCatalogService _catalogService = catalogService;

    [McpServerResource(UriTemplate = "hsds://profiles", Name = "hsds_profiles", MimeType = "application/json")]
    [Description("Configured Open Referral / HSDS profile versions and specification URLs.")]
    public string GetProfiles() =>
        JsonSerializer.Serialize(_catalogService.ListProfiles(), SerializerOptions);

    [McpServerResource(UriTemplate = "hsds://{profile}/entities", Name = "hsds_profile_entities", MimeType = "application/json")]
    [Description("List of schema entities and endpoints for a specific HSDS profile.")]
    public async Task<string> GetProfileEntitiesAsync(
        string profile,
        CancellationToken cancellationToken = default)
    {
        var entities = await _catalogService.ListEntitiesAsync(profile, cancellationToken);
        return JsonSerializer.Serialize(entities, SerializerOptions);
    }

    [McpServerResource(UriTemplate = "hsds://{profile}/schemas/{entity}", Name = "hsds_entity_schema", MimeType = "application/json")]
    [Description("Resolved JSON Schema slice for a single HSDS entity.")]
    public async Task<string> GetEntitySchemaAsync(
        string profile,
        string entity,
        CancellationToken cancellationToken = default)
    {
        var schema = await _catalogService.GetEntitySchemaAsync(profile, entity, includeFullSchema: true, cancellationToken);
        return schema.SchemaJson ?? "{}";
    }

    [McpServerResource(UriTemplate = "hsds://examples", Name = "hsds_examples_index", MimeType = "application/json")]
    [Description("Index of available canonical HSDS mock example fixtures (pass, warn, fail).")]
    public string GetExamplesIndex() =>
        JsonSerializer.Serialize(_catalogService.ListMockExamples(), SerializerOptions);

    [McpServerResource(UriTemplate = "hsds://examples/{variant}/{name}", Name = "hsds_example_fixture", MimeType = "application/json")]
    [Description("Canonical HSDS mock example JSON fixture (e.g. variant=V3.0-UK-Default, name=service_full).")]
    public Task<string> GetExampleFixtureAsync(
        string variant,
        string name,
        CancellationToken cancellationToken = default) =>
        _catalogService.GetMockExampleAsync(variant, name, cancellationToken);
}
