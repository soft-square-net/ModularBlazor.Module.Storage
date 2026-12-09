using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Blobs;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Office;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure;

public static class InfrastructureServiceExtensions
{
    /// <summary>
    /// The module's data access and blob provider, in the module's own container: the tenant DbContext (and through it
    /// <c>IRepository&lt;T&gt;</c> for the aggregates), the store the use cases share, and the blob stores: the
    /// local disk ("Storage:Local") and the named connections ("Storage:Connections:{name}": S3 / MinIO, or a folder);
    /// the virus scanner (ClamAV, "Storage:ClamAV"), the thumbnailer (ImageSharp) and the office engine (Collabora Online,
    /// "Storage:Office").
    /// </summary>
    public static IServiceCollection AddInfrastructureServices(this IServiceCollection services, IConfiguration settings)
    {
        services.AddTenantDbContext<StorageDbContext>();
        services.AddIntegrationEvents<StorageDbContext>(o => o.Source = "storage");
        services.AddScoped<IStorageStore, StorageStore>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.IQuotaStore, Quotas.QuotaStore>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Costs.ICostStore, Costs.CostStore>();
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        services.AddHttpClient(Quotas.OrganizationUnitTree.ClientName, client => client.Timeout = TimeSpan.FromSeconds(10));
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.IUnitTree, Quotas.OrganizationUnitTree>();

        services.Configure<LocalBlobOptions>(settings.GetSection("Storage:Local"));
        services.Configure<BlobConnectionsOptions>(settings.GetSection("Storage"));
        // The stores and their S3 clients are shared; a request sees them through its tenant's own connections.
        services.AddSingleton<BlobStores>();
        services.AddSingleton<TenantConnectionCache>(sp => new TenantConnectionCache(sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<soft.square.net.WebApi.Modules.Storage.UseCases.Buckets.IConnectionCache>(sp => sp.GetRequiredService<TenantConnectionCache>());
        // The reader makes the tenant's database context only when it reads connections (never for a request without a tenant).
        services.AddScoped(sp => ActivatorUtilities.CreateInstance<TenantConnectionReader>(sp, (Func<IStorageStore>)(() => sp.GetRequiredService<IStorageStore>())));
        services.AddScoped<ITenantConnectionSource>(sp => sp.GetRequiredService<TenantConnectionReader>());
        services.AddScoped<IBlobStores, ScopedBlobStores>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Buckets.IBucketAdmin, BucketAdmin>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Exchange.ITicketFetcher, TicketFetcher>();
        services.AddSingleton<IFileScanner, ClamAvScanner>();
        services.AddSingleton<IThumbnailer, ImageSharpThumbnailer>();
        services.AddSingleton<IImageRenderer, ImageSharpRenderer>();
        services.AddSingleton<IOfficeEngine, CollaboraEngine>();
        return services;
    }
}
