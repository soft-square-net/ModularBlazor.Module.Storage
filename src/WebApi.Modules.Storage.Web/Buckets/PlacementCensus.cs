using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Buckets;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

namespace soft.square.net.WebApi.Modules.Storage.Web.Buckets;

/// <summary>
/// Every placement in use: <c>Storage:Default</c> ("default") and each active tenant's, as it applies (its own setting,
/// read in a scope of that tenant, over the host's), with their Cool and Archive tiers. A tenant whose database cannot be
/// read (Storage not migrated there yet) counts with the host's settings only.
/// </summary>
internal sealed class PlacementCensus(IServiceProvider services, ITenantDirectory tenants, IOptions<StorageOptions> options, ILoggerFactory loggers)
    : IPlacementCensus
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.Admin");
    private IReadOnlyList<PlacementUse>? _all;

    public async Task<IReadOnlyList<PlacementUse>> AllAsync(CancellationToken ct)
    {
        if (_all is not null) return _all;
        var uses = new List<PlacementUse>();
        Add(uses, "default", options.Value.Default);
        foreach (var tenant in tenants.All.Where(t => t.IsActive))
        {
            var placement = options.Value.PlacementOf(tenant.Id);
            try
            {
                await using var scope = services.CreateTenantScope(tenant);
                var store = scope.ServiceProvider.GetRequiredService<IStorageStore>();
                placement = StoragePlacements.Merge(placement, await store.PlacementSettingAsync(ct));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogDebug(e, "Storage: the placement setting of {Tenant} could not be read; its host settings count.", tenant.Id);
            }
            Add(uses, $"tenant {tenant.Id}", placement);
        }
        return _all = uses;
    }

    private static void Add(List<PlacementUse> uses, string who, BlobPlacement placement)
    {
        uses.Add(new PlacementUse(who, Connection(placement.Connection), placement.Bucket));
        if (placement.Cool is { } cool) uses.Add(new PlacementUse($"{who} (cool tier)", Connection(cool.Connection), cool.Bucket));
        if (placement.Deep is { } deep) uses.Add(new PlacementUse($"{who} (deep tier)", Connection(deep.Connection), deep.Bucket));
        if (placement.Archive is { } archive) uses.Add(new PlacementUse($"{who} (archive tier)", Connection(archive.Connection), archive.Bucket));
    }

    private static string Connection(string? name) => string.IsNullOrWhiteSpace(name) ? BlobLocations.LocalDisk : name.Trim();
}
