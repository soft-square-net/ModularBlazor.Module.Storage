using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Placement;

/// <summary>
/// A collection of the tenant's shared files by its name (the top of the shared files only), for the service that made it and lost its id:
/// <c>storage.archive-write</c>, <c>storage.lifecycle</c> or a Storage admin. Not a listing: one name, one answer.
/// </summary>
public sealed record FindCollectionQuery(string Name) : IQuery<Result<ItemDto>>;

public sealed class FindCollectionHandler(IStorageStore store, StorageCaller caller) : IQueryHandler<FindCollectionQuery, Result<ItemDto>>
{
    public async ValueTask<Result<ItemDto>> Handle(FindCollectionQuery query, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct) && !await caller.WritesForArchiveAsync(ct)) return Result<ItemDto>.Forbidden(StorageMessages.Denied);
        var top = await store.TopFolderAsync(FolderRole.Root, ct);
        if (top is null || string.IsNullOrWhiteSpace(query.Name)) return Result<ItemDto>.NotFound("There is no such collection.");
        var found = await store.ChildByNameAsync(top.Id, query.Name.Trim(), ct);
        return found is { Role: FolderRole.Collection, IsDeleted: false } ? ItemDto.From(found, StorageRights.ReadAttributes) : Result<ItemDto>.NotFound("There is no such collection.");
    }
}

/// <summary>
/// Makes a collection: a system folder (<see cref="FolderRole.Collection"/>) in the shared files (or in another collection) for
/// one owner's archived files, optionally with a placement of its own (a bucket and prefix; that part needs the rights to choose
/// a connection). For <c>storage.lifecycle</c> services (Archiving) and Storage admins; the folder inherits its parent's access.
/// A taken name is a conflict.
/// </summary>
public sealed record CreateCollectionCommand(Guid? ParentId, string Name, FolderPlacementSpec? Placement) : ICommand<Result<ItemDto>>;

public sealed class CreateCollectionHandler(IStorageStore store, StorageCaller caller, IBlobStores stores) : ICommandHandler<CreateCollectionCommand, Result<ItemDto>>
{
    public async ValueTask<Result<ItemDto>> Handle(CreateCollectionCommand command, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct) && !await caller.WritesForArchiveAsync(ct)) return Result<ItemDto>.Forbidden(StorageMessages.Denied);
        if (command.Placement is not null)
        {
            if (!await FolderPlacementRights.MayChooseAsync(caller, ct)) return Result<ItemDto>.Forbidden(StorageMessages.Denied);
            if (FolderPlacementRights.Problem(stores, command.Placement) is { } problem) return Result<ItemDto>.Invalid(new ValidationError(problem));
        }

        Item? parent;
        if (command.ParentId is { } id)
        {
            var chain = await store.ChainAsync(id, ct);
            if (chain is null || chain.Any(i => i.IsDeleted)) return Result<ItemDto>.NotFound(StorageMessages.NotFound);
            // Short of a Storage admin, collections are made at the top of the shared files or inside another collection, nowhere else.
            if (!await caller.IsAdminAsync(ct) && !StorageCaller.InCollection(chain)) return Result<ItemDto>.Forbidden(StorageMessages.Denied);
            parent = chain[^1];
        }
        else parent = await store.TopFolderAsync(FolderRole.Root, ct);
        if (parent is null) return Result<ItemDto>.NotFound("The tenant's shared files do not exist yet: open Files once first.");

        var now = caller.Now;
        var by = caller.UserId;
        Item collection;
        try
        {
            var name = ItemNames.Require(command.Name);
            if (await store.ChildByNameAsync(parent.Id, name, ct) is not null) return Result<ItemDto>.Conflict(StorageMessages.NameTaken(name));
            collection = Item.CreateCollection(parent, name, by, now);
            store.Add(collection);
            if (command.Placement is { } spec)
            {
                var placement = FolderPlacement.Create(collection.Id, spec.Connection, spec.Bucket, spec.Prefix, by, now);
                placement.SetTier(Core.BlobAggregate.StorageTier.Cool, spec.CoolConnection, spec.CoolBucket, spec.CoolPrefix, by, now);
                placement.SetTier(Core.BlobAggregate.StorageTier.Archive, spec.ArchiveConnection, spec.ArchiveBucket, spec.ArchivePrefix, by, now);
                placement.SetTier(Core.BlobAggregate.StorageTier.Deep, spec.DeepConnection, spec.DeepBucket, spec.DeepPrefix, by, now);
                store.Add(placement);
            }
        }
        catch (DomainException e)
        {
            return Result<ItemDto>.Invalid(new ValidationError(e.Message));
        }
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.CollectionCreated, collection.Id, ItemKind.Folder, collection.Name, parent.Id, null, by, now,
            command.Placement is { } p ? $"{p.Connection}|{p.Bucket}|{p.Prefix}" : null)));
        await store.SaveAsync(ct);
        return ItemDto.From(collection, StorageRights.FullControl);
    }
}
