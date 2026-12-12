using System.ComponentModel;
using ModelContextProtocol.Server;
using OpenReferralApi.Mcp.Core.Models;
using OpenReferralApi.Mcp.Core.Services;

namespace OpenReferralApi.Mcp.Core.Tools;

[McpServerToolType]
public sealed class HsdsCatalogTools(IHsdsSchemaCatalogService catalogService)
{
    private readonly IHsdsSchemaCatalogService _catalogService = catalogService;

    [McpServerTool(Name = "list_hsds_profiles")]
    [Description("Lists all configured Open Referral / HSDS profile versions and their canonical OpenAPI specification URLs.")]
    public IReadOnlyList<HsdsProfileCatalogEntry> ListHsdsProfiles() =>
        _catalogService.ListProfiles();

    [McpServerTool(Name = "list_hsds_entities")]
    [Description("Lists all schema entities and endpoints defined in a configured HSDS profile.")]
    public Task<HsdsEntityListResult> ListHsdsEntitiesAsync(
        [Description("HSDS profile version (e.g. HSDS-UK-3.0). Uses default profile if omitted.")] string? profile = null,
        CancellationToken cancellationToken = default) =>
        _catalogService.ListEntitiesAsync(profile, cancellationToken);

    [McpServerTool(Name = "get_hsds_entity_schema")]
    [Description("Returns the required fields and compact property summary for a single HSDS entity (e.g. service, organization, location, service_at_location, taxonomy, taxonomy_term). Set includeFullSchema=true only when you need the complete raw JSON Schema.")]
    public Task<HsdsEntitySchemaResult> GetHsdsEntitySchemaAsync(
        [Description("Entity or schema name (e.g. service, organization, location, service_at_location, taxonomy_term).")] string entity,
        [Description("HSDS profile version (e.g. HSDS-UK-3.0). Uses default profile if omitted.")] string? profile = null,
        [Description("Include the full raw JSON Schema string (default false to keep responses compact for local models).")] bool includeFullSchema = false,
        CancellationToken cancellationToken = default) =>
        _catalogService.GetEntitySchemaAsync(profile, entity, includeFullSchema, cancellationToken);
}
