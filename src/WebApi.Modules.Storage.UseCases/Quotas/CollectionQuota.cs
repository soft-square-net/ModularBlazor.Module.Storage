using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>A collection's limit and what its folder holds, from the quota tree's counters.</summary>
public sealed record CollectionQuotaDto(Guid FolderId, long? Limit, long Used, long Pending, long Files, bool Enforcing);

/// <summary>
/// Sets the byte limit of a collection (the central archive's per-publication quota): the quota tree gets a node of kind
/// <see cref="QuotaKind.Collection"/> under the tenant and the folder is bound to it, so every file written below the folder is
/// counted (and, when the tenant enforces quotas, refused past the limit) and the reconcile job keeps the counters honest.
/// A null limit takes the limit away (the node stays, so the use is still counted). For <c>storage.lifecycle</c> services and Storage admins.
/// </summary>
public sealed record SetCollectionQuotaCommand(Guid FolderId, long? Limit) : ICommand<Result<CollectionQuotaDto>>;

public sealed class SetCollectionQuotaHandler(IStorageStore store, IQuotaStore quotas, StorageCaller caller, QuotaUnits units, QuotaLedger ledger)
    : ICommandHandler<SetCollectionQuotaCommand, Result<CollectionQuotaDto>>
{
    public async ValueTask<Result<CollectionQuotaDto>> Handle(SetCollectionQuotaCommand c, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct) && !await caller.ManagesLifecycleAsync(ct) && !await caller.WritesForArchiveAsync(ct)) return Result<CollectionQuotaDto>.Forbidden(StorageMessages.Denied);
        if (c.Limit is < 0) return Result<CollectionQuotaDto>.Invalid(new ValidationError("A quota cannot be negative."));
        var chain = await store.ChainAsync(c.FolderId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted) || chain[^1] is not { Role: FolderRole.Collection } folder)
            return Result<CollectionQuotaDto>.NotFound("There is no such collection.");

        var scope = QuotaScopes.Unit(folder.Id);
        var now = caller.Now;
        try
        {
            var node = await quotas.NodeAsync(scope, ct);
            if (node is null)
            {
                node = QuotaNode.Create(QuotaKind.Collection, scope, folder.Name, null, QuotaScopes.Tenant, caller.UserId, now);
                quotas.Add(node);
            }
            if (folder.UnitId != folder.Id)
            {
                // What the folder holds already moves from its old unit (or the tenant) to the collection's node.
                var before = await units.UnitOfAsync(chain, ct);
                var below = await store.SubtreeAsync(folder, ct);
                var (bytes, versions) = QuotaUnits.InheritingBytes([folder, .. below]);
                await quotas.SaveAsync(ct); // the node must exist before the chain can name it
                var moved = await ledger.TransferAsync(before, folder.Id, bytes, versions, force: true, ct);
                if (!moved.IsSuccess) return moved.As<CollectionQuotaDto>();
                folder.BindUnit(folder.Id, caller.UserId, now);
            }
            node.SetLimits(c.Limit, QuotaMode.Cap, false, null, null, caller.UserId, now);
            await quotas.SaveAsync(ct);
            await quotas.EnsureCountersAsync([scope], ct);
            await store.SaveAsync(ct);
            await ledger.AnnounceAsync(new ChargePoint(folder.Id, caller.UserId), ct);
        }
        catch (DomainException e) { return Result<CollectionQuotaDto>.Invalid(new ValidationError(e.Message)); }
        return await new GetCollectionQuotaHandler(store, quotas, caller, ledger).Handle(new GetCollectionQuotaQuery(c.FolderId), ct);
    }
}

/// <summary>A collection's limit and use (<c>storage.lifecycle</c> services and Storage admins); a collection without a node reads as unlimited and empty.</summary>
public sealed record GetCollectionQuotaQuery(Guid FolderId) : IQuery<Result<CollectionQuotaDto>>;

public sealed class GetCollectionQuotaHandler(IStorageStore store, IQuotaStore quotas, StorageCaller caller, QuotaLedger ledger)
    : IQueryHandler<GetCollectionQuotaQuery, Result<CollectionQuotaDto>>
{
    public async ValueTask<Result<CollectionQuotaDto>> Handle(GetCollectionQuotaQuery q, CancellationToken ct)
    {
        if (!await caller.IsAdminAsync(ct) && !await caller.ManagesLifecycleAsync(ct) && !await caller.WritesForArchiveAsync(ct)) return Result<CollectionQuotaDto>.Forbidden(StorageMessages.Denied);
        var chain = await store.ChainAsync(q.FolderId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted) || chain[^1] is not { Role: FolderRole.Collection } folder)
            return Result<CollectionQuotaDto>.NotFound("There is no such collection.");
        var picture = await ledger.PictureAsync(ct);
        var scope = QuotaScopes.Unit(folder.Id);
        var f = picture.Figures(scope);
        return new CollectionQuotaDto(folder.Id, picture.Node(scope)?.Limit, f.Used, f.Pending, picture.Counter(scope)?.Files ?? 0, picture.Enforcing);
    }
}
