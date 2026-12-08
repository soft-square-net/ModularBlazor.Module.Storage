using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Lookups;
using soft.square.net.WebApi.Modules.Storage.Core.GroupAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Storage.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Lookups;

namespace soft.square.net.WebApi.Modules.Storage.Web.Lookups;

/// <summary>
/// Storage's lookups, for other modules' settings that point at a place in Storage (DynamicFields' Asset "start
/// folder", Archiving's policy targets). Files are not a lookup: picking a file stays with Storage's file picker.
/// <list type="bullet">
/// <item><c>storage.folders</c>: a tree (<c>Hierarchy</c> on the nearest listable folder above) of the folders the caller
/// may list. The access lists are evaluated inside <c>Source</c>, so search, resolve and every level only ever see
/// folders the caller may open; Storage admins see all. Filters: the top folder, a Storage group the folder is open to,
/// public, and whether the caller may add files.</item>
/// <item><c>storage.groups</c>: the tenant's Storage groups, the values of the folders' group filter.</item>
/// </list>
/// Both need the module's door permission (<c>storage.access</c>; Storage has no <c>storage.read</c>).
/// </summary>
public sealed class StorageLookups : ILookupModule
{
    public const string Folders = "folders";
    public const string Groups = "groups";

    public void Register(ILookupBuilder lookups)
    {
        lookups.For<FolderChoice>(Folders)
            .Label("Storage folders", "The folders you may open in Storage, as a tree. Files are picked with Storage's file picker.")
            .Permission(StoragePermissions.Access)
            .Source(FolderSource)
            .Key(f => f.Id)
            .Text(f => f.Name)
            .Text("ar", f => f.NameAr)
            .SearchOn(nameof(FolderChoice.Name), nameof(FolderChoice.NameAr), nameof(FolderChoice.Path))
            .OrderBy(f => f.Name)
            .Hierarchy(nameof(FolderChoice.ParentId))
            .FilterOn(nameof(FolderChoice.TopId), "Top folder", valueLookup: "storage." + Folders)
            .FilterOn(nameof(FolderChoice.Groups), "Storage group", valueLookup: "storage." + Groups)
            .FilterOn(nameof(FolderChoice.IsPublic), "Public")
            .FilterOn(nameof(FolderChoice.CanWrite), "Can add files")
            .Columns(nameof(FolderChoice.Path), nameof(FolderChoice.IsPublic), nameof(FolderChoice.CanWrite));

        lookups.For<StorageGroup>(Groups)
            .Label("Storage groups", "The groups that Storage's access lists name.")
            .Permission(StoragePermissions.Access)
            .Source(services => services.GetRequiredService<StorageDbContext>().Groups)
            .Key(g => g.Id)
            .Text(g => g.Name)
            .SearchOn(nameof(StorageGroup.Name))
            .OrderBy(g => g.Name);
    }

    /// <summary>
    /// The folders the caller may list, evaluated in memory (the access lists need each folder's chain, which SQL cannot
    /// express); the lookup then filters, orders and pages the list. Source is synchronous, so this waits on the read.
    /// </summary>
    internal static IQueryable<FolderChoice> FolderSource(IServiceProvider services)
    {
        var ct = services.GetService<IHttpContextAccessor>()?.HttpContext?.RequestAborted ?? CancellationToken.None;
        return services.GetRequiredService<FolderChoices>().ListAsync(ct).GetAwaiter().GetResult().AsQueryable();
    }
}
