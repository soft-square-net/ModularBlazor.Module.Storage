using soft.square.net.WebApi.Contracts.Tenancy;
using Carter;
using soft.square.net.WebApi.Modules.Storage.Web.Access;
using soft.square.net.WebApi.Modules.Storage.Web.Buckets;
using soft.square.net.WebApi.Modules.Storage.Web.Events;
using soft.square.net.WebApi.Modules.Storage.Web.Exchange;
using soft.square.net.WebApi.Modules.Storage.Web.Holds;
using soft.square.net.WebApi.Modules.Storage.Web.Images;
using soft.square.net.WebApi.Modules.Storage.Web.Items;
using soft.square.net.WebApi.Modules.Storage.Web.Office;
using soft.square.net.WebApi.Modules.Storage.Web.Placement;
using soft.square.net.WebApi.Modules.Storage.Web.Costs;
using soft.square.net.WebApi.Modules.Storage.Web.Quotas;
using soft.square.net.WebApi.Modules.Storage.Web.Restores;
using soft.square.net.WebApi.Modules.Storage.Web.Sharing;
using soft.square.net.WebApi.Modules.Storage.Web.Uploads;
using soft.square.net.WebApi.Modules.Storage.Web.Withdrawals;

namespace soft.square.net.WebApi.Modules.Storage.Web;

/// <summary>
/// The module's route table and its only Carter module (the runtime maps it under <c>/api/storage</c>). Every route
/// needs <c>storage.access</c> or <c>storage.admin</c>, except the signed download links, share links, public folders and their image renditions
/// (anonymous: the signature, the link or the folder is the authorization), the office editor's WOPI calls (anonymous: the
/// session's access token and the editor's signature), group administration (<c>storage.admin</c>)
/// the files' lifecycle (holds and tiers: <c>storage.lifecycle</c> for other modules' services, or Storage users who may read the file)
/// withdrawals (<c>storage.withdraw</c>, or Storage users who may read the file, to read them)
/// the event feed (<c>storage.events</c>, for workflow services, or <c>storage.admin</c>)
/// a file's properties, download link and export ticket by id (<c>storage.archive-read</c> too, for Archiving's service client)
/// collections and their quota, imports by ticket and deleting a file (<c>storage.archive-write</c> too, for Archiving's service client in the archive tenant; the use cases keep it to collections)
/// the quota tree (<c>storage.admin</c> or <c>storage.quota.manage</c> on a unit; everyone who uses Storage reads their own bars)
/// and bucket administration (<c>platform.modules.manage</c>: connections, buckets, tenants' placements; the tenant's own placement is read by <c>storage.admin</c> too).
/// </summary>
public sealed class StorageRoutes : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var storage = app.MapGroup("").AddEndpointFilter<StorageProblemsFilter>();

        var users = storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin);
        ItemEndpoints.Map(users);
        UploadEndpoints.Map(users);
        AccessEndpoints.Map(users);
        ShareEndpoints.Map(users);
        ImageEndpoints.Map(users);
        OfficeEndpoints.Map(users);
        QuotaEndpoints.Map(users);
        ExchangeEndpoints.Map(users);
        PlacementEndpoints.Map(users);

        // Single-file reads by id: Storage users, and the archive's service client (storage.archive-read: no listing, no writing).
        var readOne = storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin, StoragePermissions.ArchiveRead);
        ItemEndpoints.MapReadOne(readOne);
        ExchangeEndpoints.MapExportTicket(readOne);

        // The central archive's intake (storage.archive-write): collections and their quota, imports, restores and deleting a file; the use cases keep it to collections.
        var intake = storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin, StoragePermissions.ArchiveWrite);
        PlacementEndpoints.MapCollections(intake);
        ExchangeEndpoints.MapImports(intake);
        ItemEndpoints.MapDelete(intake);

        var admins = storage.MapGroup("").RequirePermission(StoragePermissions.Admin);
        AccessEndpoints.MapAdmin(admins);
        ItemEndpoints.MapAdmin(admins);
        QuotaEndpoints.MapAdmin(admins);

        // The Quotas page: Storage admins, and quota managers of units (the use cases check the unit).
        QuotaEndpoints.MapManage(storage.MapGroup("").RequirePermission(StoragePermissions.Admin, StoragePermissions.QuotaManage));

        HoldEndpoints.Map(storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin, StoragePermissions.Lifecycle));
        RestoreEndpoints.Map(storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin, StoragePermissions.Lifecycle, StoragePermissions.ArchiveWrite));
        // Costs: the use cases tell the report (admin or lifecycle) from the price table's writes (admin).
        CostEndpoints.Map(storage.MapGroup("").RequirePermission(StoragePermissions.Admin, StoragePermissions.Lifecycle));

        WithdrawalEndpoints.Map(storage.MapGroup("").RequirePermission(StoragePermissions.Access, StoragePermissions.Admin,
            StoragePermissions.Withdraw, StoragePermissions.LegalHolds, StoragePermissions.Lifecycle));

        EventEndpoints.Map(storage.MapGroup("").RequirePermission(StoragePermissions.Events, StoragePermissions.Admin));

        // Connections, buckets and tenants' placements: platform admins, with or without a tenant.
        var platform = storage.MapGroup("").RequirePermission(PlatformPermissions.ModulesManage).TenantOptional();
        BucketEndpoints.MapPlatform(platform);
        ConnectionEndpoints.MapPlatform(platform);
        BucketEndpoints.MapTenant(storage.MapGroup("").RequirePermission(StoragePermissions.Admin, PlatformPermissions.ModulesManage));

        // The tenant's own connections: its connection managers (never while acting), or a platform admin inside the tenant.
        ConnectionEndpoints.MapTenant(storage.MapGroup("").RequirePermission(StoragePermissions.Connections, PlatformPermissions.ModulesManage));
        PlacementEndpoints.MapManage(storage.MapGroup("").RequirePermission(StoragePermissions.Connections, PlatformPermissions.ModulesManage));

        ItemEndpoints.MapLinks(storage);
        ShareEndpoints.MapAnonymous(storage);
        ImageEndpoints.MapAnonymous(storage);
        OfficeEndpoints.MapWopi(storage);
    }
}
