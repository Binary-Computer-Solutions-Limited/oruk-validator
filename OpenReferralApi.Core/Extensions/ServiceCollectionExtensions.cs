using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenReferralApi.Core.Services;

namespace OpenReferralApi.Core.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers core OpenReferral validation, schema resolution, discovery, and source inspection services.
    /// Shared by both the ASP.NET Core web host and standalone MCP hosts.
    /// </summary>
    public static IServiceCollection AddOpenReferralCore(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<SpecificationOptions>(
            configuration.GetSection(SpecificationOptions.SectionName));

        services.Configure<CacheOptions>(
            configuration.GetSection(CacheOptions.SectionName));

        services.Configure<SchemaResolutionOptions>(
            configuration.GetSection(SchemaResolutionOptions.SectionName));

        services.Configure<SecurityOptions>(
            configuration.GetSection(SecurityOptions.SectionName));

        services.Configure<OpenApiValidationServerOptions>(
            configuration.GetSection(OpenApiValidationServerOptions.SectionName));

        services.AddHttpClient(nameof(OpenApiValidationService), client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", "OpenReferral-Validator/1.0");
            client.Timeout = TimeSpan.FromMinutes(2);
        })
        .ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var securityOpts = sp.GetRequiredService<IOptions<SecurityOptions>>().Value;
            var handler = new HttpClientHandler();

            if (!securityOpts.ValidateSslCertificates)
            {
                handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            }

            handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

            return handler;
        });

        services.AddHttpClient();

        services.AddMemoryCache(options =>
        {
            var cacheOpts = configuration.GetSection(CacheOptions.SectionName).Get<CacheOptions>() ?? new CacheOptions();
            options.SizeLimit = cacheOpts.MaxSizeMB * 1024 * 1024;
        });

        services.AddScoped<IPathParsingService, PathParsingService>();
        services.AddSingleton<IRequestProcessingService, RequestProcessingService>();

        services.AddScoped<IRemoteSchemaLoader>(sp => new RemoteSchemaLoader(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<ILogger<RemoteSchemaLoader>>(),
            sp.GetRequiredService<IMemoryCache>(),
            sp.GetRequiredService<IOptions<CacheOptions>>(),
            sp.GetService<IOptions<SchemaResolutionOptions>>()?.Value?.KnownJsonSchemaUrls,
            sp.GetService<IOptions<SchemaResolutionOptions>>()?.Value?.WarnOnUnknownJsonSchemaDraft ?? true
        ));

        services.AddScoped<ISchemaResolverService, SchemaResolverService>();
        services.AddScoped<IJsonValidatorService, JsonValidatorService>();
        services.AddScoped<IAuthenticationValidationService, AuthenticationValidationService>();
        services.AddScoped<IOpenApiSpecificationService, OpenApiSpecificationService>();
        services.AddScoped<IHsdsComplianceService, HsdsComplianceService>();
        services.AddScoped<IEndpointTestingService, EndpointTestingService>();
        services.AddScoped<IOpenApiValidationService, OpenApiValidationService>();
        services.AddScoped<IProfileDiscoveryService, ProfileDiscoveryService>();
        services.AddScoped<IOpenReferralUKValidationResponseMapper, OpenReferralUKValidationResponseMapper>();
        services.AddScoped<ISourceApiInspector, SourceApiInspector>();

        return services;
    }
}
