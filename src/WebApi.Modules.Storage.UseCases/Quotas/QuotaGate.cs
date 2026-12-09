using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Quotas;

/// <summary>
/// What the write paths ask of the quota tree, in terms of items: an upload's reservation, the charge of a version, the
/// bytes a purge or a pruned version gives back, a move into another unit's folder. The handlers take it as an optional
/// dependency, so a host without the ledger (the unit tests of the old paths) is unchanged.
/// </summary>
public sealed class QuotaGate(QuotaLedger ledger, QuotaUnits units, IStorageStore store)
{
    /// <summary>Reserves an upload's bytes against the unit of its folder and the person; returns the unit (null: the tenant's).</summary>
    public async Task<Result<Guid?>> ReserveUploadAsync(IReadOnlyList<Item> folderChain, string user, long size, CancellationToken ct)
    {
        var unit = await units.UnitOfAsync(folderChain, ct);
        var reserved = await ledger.ReserveAsync(new ChargePoint(unit, user), size, ct);
        return reserved.IsSuccess ? unit : reserved.As<Guid?>();
    }

    public Task CommitUploadAsync(Guid? unit, string user, long size, CancellationToken ct) => ledger.CommitAsync(new ChargePoint(unit, user), size, ct);

    public Task ReleaseUploadAsync(Guid? unit, string user, long size, CancellationToken ct) => ledger.ReleaseAsync(new ChargePoint(unit, user), size, ct);

    /// <summary>A new version of <paramref name="file"/> (or <paramref name="bytes"/> more in place; negative: fewer) made by <paramref name="user"/>.</summary>
    public async Task<Result> ChargeFileAsync(Item file, string user, long bytes, int versions, CancellationToken ct)
    {
        if (bytes == 0 && versions == 0) return Result.Success();
        var unit = await UnitOfFileAsync(file, ct);
        if (bytes < 0 || versions < 0)
        {
            await ledger.UnchargeAsync(new ChargePoint(unit, user), -bytes, -versions, ct);
            return Result.Success();
        }
        return await ledger.ChargeAsync(new ChargePoint(unit, user), bytes, versions, ct);
    }

    /// <summary>New files made in a folder (copies): checked and charged to the folder's unit and the person.</summary>
    public async Task<Result> ChargeNewFilesAsync(IReadOnlyList<Item> folderChain, string user, long bytes, int versions, CancellationToken ct)
    {
        var unit = await units.UnitOfAsync(folderChain, ct);
        return await ledger.ChargeAsync(new ChargePoint(unit, user), bytes, versions, ct);
    }

    public async Task GiveBackNewFilesAsync(IReadOnlyList<Item> folderChain, string user, long bytes, int versions, CancellationToken ct)
    {
        var unit = await units.UnitOfAsync(folderChain, ct);
        await ledger.UnchargeAsync(new ChargePoint(unit, user), bytes, versions, ct);
    }

    /// <summary>Versions of a file that are gone for good (deleted or pruned): each one's bytes go back to its maker.</summary>
    public async Task GiveBackVersionsAsync(Item file, IEnumerable<FileVersion> removed, CancellationToken ct)
    {
        var unit = await UnitOfFileAsync(file, ct);
        foreach (var by in removed.GroupBy(v => v.CreatedBy))
            await ledger.UnchargeAsync(new ChargePoint(unit, by.Key), by.Sum(v => v.Size), by.Count(), ct);
    }

    /// <summary>An item and everything below it is purged: every version's bytes go back to its unit and maker.</summary>
    public async Task GiveBackPurgedAsync(Item root, IReadOnlyList<Item> items, CancellationToken ct)
    {
        var chain = await store.ChainAsync(root.Id, ct);
        if (chain is null) return;
        var charges = await units.ChargesOfAsync(await units.UnitOfAsync(chain, ct), items, ct);
        foreach (var ((unit, user), (bytes, versions)) in charges.Parts)
            await ledger.UnchargeAsync(new ChargePoint(unit, user), bytes, versions, ct);
    }

    /// <summary>
    /// An item moves into <paramref name="destination"/>: what it costs leaves its old unit for the folder's, unless it (or its
    /// folder) is bound to a unit of its own. Refused when the new unit has no room (unless <paramref name="force"/>).
    /// </summary>
    public async Task<Result> MoveAsync(Item item, IReadOnlyList<Item> sourceChain, IReadOnlyList<Item> destination, bool force, CancellationToken ct)
    {
        if (item.UnitId is not null || item.Role == FolderRole.Home) return Result.Success();
        var from = await units.UnitOfAsync([.. sourceChain.Take(sourceChain.Count - 1)], ct);
        var to = await units.UnitOfAsync(destination, ct);
        if (from == to) return Result.Success();
        var (bytes, versions) = QuotaUnits.InheritingBytes([item, .. item.IsFolder ? await store.SubtreeAsync(item, ct) : []]);
        return await ledger.TransferAsync(from, to, bytes, versions, force, ct);
    }

    private async Task<Guid?> UnitOfFileAsync(Item file, CancellationToken ct) =>
        await store.ChainAsync(file.Id, ct) is { } chain ? await units.UnitOfAsync(chain, ct) : null;
}
