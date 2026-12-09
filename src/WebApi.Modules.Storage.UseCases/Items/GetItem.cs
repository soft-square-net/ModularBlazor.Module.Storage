using soft.square.net.WebApi.Modules.Storage.UseCases.Access;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Items;

/// <summary>An item's properties: the details pane and the Properties dialog (needs Read attributes).</summary>
public sealed record GetItemQuery(Guid Id) : IQuery<Result<ItemDetail>>;

public sealed class GetItemHandler(IStorageStore store, ItemAccess access, StorageCaller caller) : IQueryHandler<GetItemQuery, Result<ItemDetail>>
{
    public async ValueTask<Result<ItemDetail>> Handle(GetItemQuery query, CancellationToken ct)
    {
        // storage.archive-read: this one item by id, whatever its access list says, and shown with the rights to read it, no more.
        if (!await caller.IsAdminAsync(ct) && await caller.ReadsForArchiveAsync(ct))
        {
            var chain = await store.ChainAsync(query.Id, ct);
            if (chain is null || chain.Any(i => i.IsDeleted)) return Result<ItemDetail>.NotFound(StorageMessages.NotFound);
            return await ItemDetails.OfAsync(store, new Reached(chain, StorageRights.ReadAttributes | StorageRights.ListFolder), ct);
        }
        var reached = await access.ReachAsync(query.Id, StorageRights.ReadAttributes, ct);
        if (!reached.IsSuccess) return reached.As<ItemDetail>();
        return await ItemDetails.OfAsync(store, reached.Value, ct);
    }
}
