using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Storage.Infrastructure;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Behaviors;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Events;
using soft.square.net.WebApi.Modules.Storage.UseCases.Images;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.SharedKernel;
using soft.square.net.WebApi.Modules.Storage.Web.Extensions;

namespace soft.square.net.WebApi.Modules.Storage.Web.Configurations;

public static class ServiceConfigs
{
    /// <summary>
    /// Everything the module registers, in the module's own container (never the host's): settings, data access, the
    /// blob provider, the access services the use cases share, signed download links, the outbox writer, the background
    /// sweeper and processor (scans, thumbnails), and the mediator.
    /// </summary>
    public static IServiceCollection AddServiceConfigs(this IServiceCollection services, IConfiguration settings)
    {
        services.Configure<StorageOptions>(settings.GetSection("Storage"));
        services.AddInfrastructureServices(settings);

        services.AddScoped<StorageCaller>();
        services.AddScoped<ItemAccess>();
        services.AddScoped<Purger>();
        services.AddScoped<soft.square.net.WebApi.Contracts.Files.IFileIngestor, soft.square.net.WebApi.Modules.Storage.UseCases.Ingest.StorageFileIngestor>();
        services.AddScoped<PeopleBook>();
        services.AddScoped<AclReader>();
        services.AddScoped<Sharer>();
        services.AddScoped<ICallerProfile, CallerProfile>();
        services.AddScoped<ThumbnailLinks>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Lookups.FolderChoices>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Withdrawals.WithdrawnFiles>();
        services.AddScoped<ImageSources>();
        services.AddScoped<RenditionSweeper>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Holds.TierMover>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Placement.RelocationMover>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Placement.FixityJob>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Restores.RestoreRunner>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Costs.UsageSnapshotJob>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Costs.FolderScopes>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Costs.PriceBook>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Exchange.ImportRunner>();
        services.AddSingleton<soft.square.net.WebApi.Modules.Storage.UseCases.Exchange.IExportTickets, ExportTickets>();
        services.AddScoped<VersionPruner>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.QuotaLedger>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.QuotaUnits>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.QuotaGate>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.QuotaReconciler>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.QuotaAccess>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Quotas.SyncQuotaUnitsHandler>();
        services.AddScoped<IDomainEventHandler<ItemEvent>, ItemEventWriter>();
        services.AddHostedService<StorageSweeper>();
        services.AddSingleton<StorageWork>();
        services.AddSingleton<IStorageWork>(sp => sp.GetRequiredService<StorageWork>());
        services.AddHostedService<StorageProcessor>();
        services.AddSingleton<IDownloadTickets, DownloadTickets>();
        services.AddSingleton<IOfficeTickets, OfficeTickets>();
        services.AddScoped<WopiAccess>();
        services.AddScoped<WopiWrites>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Buckets.BucketAudit>();
        services.AddScoped<soft.square.net.WebApi.Modules.Storage.UseCases.Buckets.IPlacementCensus, Buckets.PlacementCensus>();

        services.AddMediator(options =>
        {
            // Scoped: handlers use the request's tenant DbContext and the caller's access scopes.
            options.ServiceLifetime = ServiceLifetime.Scoped;
            options.Assemblies = [typeof(ListFolderQuery)];
            options.PipelineBehaviors = [typeof(LoggingBehavior<,>)];
        });
        return services;
    }
}
