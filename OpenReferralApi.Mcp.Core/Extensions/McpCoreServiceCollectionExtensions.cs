using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenReferralApi.Mcp.Core.Configuration;
using OpenReferralApi.Mcp.Core.Resources;
using OpenReferralApi.Mcp.Core.Services;
using OpenReferralApi.Mcp.Core.Tools;

namespace OpenReferralApi.Mcp.Core.Extensions;

public static class McpCoreServiceCollectionExtensions
{
    public static IServiceCollection AddOpenReferralMcpCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<OpenReferralMcpOptions>(
            configuration.GetSection(OpenReferralMcpOptions.SectionName));

        services.AddScoped<IHsdsSchemaCatalogService, HsdsSchemaCatalogService>();

        return services;
    }

    public static IMcpServerBuilder WithOpenReferralToolsAndResources(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .WithToolsFromAssembly(typeof(ValidationTools).Assembly)
            .WithResourcesFromAssembly(typeof(HsdsSchemaResources).Assembly);
    }
}
