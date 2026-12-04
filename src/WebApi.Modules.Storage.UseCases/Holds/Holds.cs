using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Holds;

/// <summary>A hold on a file (see <see cref="Hold"/>): <see cref="FileVersion"/> null holds every version.</summary>
public sealed record HoldDto(Guid Id, Guid ItemId, int? FileVersion, string Owner, string Reference, string? Reason, bool Legal,
    DateTimeOffset CreatedAt, string CreatedBy)
{
    public static HoldDto From(Hold h) => new(h.Id, h.ItemId, h.FileVersion, h.Owner, h.Reference, h.Reason, h.Legal, h.CreatedAt, h.CreatedBy);
}

/// <summary>
/// A file's holds, oldest first. Anyone who may read the file sees them (the Properties pane says why it cannot be
/// deleted); callers that manage the lifecycle (<c>storage.lifecycle</c>, Storage admins) see any file's.
/// </summary>
public sealed record GetHoldsQuery(Guid ItemId) : IQuery<Result<IReadOnlyList<HoldDto>>>;

public sealed class GetHoldsHandler(IStorageStore store, ItemAccess access, StorageCaller caller) : IQueryHandler<GetHoldsQuery, Result<IReadOnlyList<HoldDto>>>
{
    public async ValueTask<Result<IReadOnlyList<HoldDto>>> Handle(GetHoldsQuery query, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct))
        {
            var reached = await access.ReachAsync(query.ItemId, StorageRights.ReadAttributes, ct);
            if (!reached.IsSuccess) return reached.As<IReadOnlyList<HoldDto>>();
        }
        var holds = await store.HoldsOfAsync([query.ItemId], ct);
        return holds.OrderBy(h => h.CreatedAt).Select(HoldDto.From).ToList();
    }
}

/// <summary>
/// Places a hold on a file, or on one of its versions (<c>storage.lifecycle</c> or a Storage admin; no access list is
/// read). The same owner, reference and version again answers the hold already there. The file must exist and not be
/// in the recycle bin.
/// </summary>
public sealed record PlaceHoldCommand(Guid ItemId, int? FileVersion, string Owner, string Reference, string? Reason = null, bool Legal = false)
    : ICommand<Result<HoldDto>>;

public sealed class PlaceHoldHandler(IStorageStore store, StorageCaller caller) : ICommandHandler<PlaceHoldCommand, Result<HoldDto>>
{
    public async ValueTask<Result<HoldDto>> Handle(PlaceHoldCommand command, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct)) return Result<HoldDto>.Forbidden(StorageMessages.Denied);
        var chain = await store.ChainAsync(command.ItemId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted)) return Result<HoldDto>.NotFound(StorageMessages.NotFound);
        var file = chain[^1];
        if (file.IsFolder) return Result<HoldDto>.Invalid(new ValidationError("A hold is placed on a file, not on a folder."));
        if (command.FileVersion is { } number && file.Versions.All(v => v.Number != number))
            return Result<HoldDto>.NotFound($"'{file.Name}' has no version {number}.");
        try
        {
            var existing = (await store.HoldsOfAsync([file.Id], ct)).FirstOrDefault(h => h.IsSame(command.FileVersion, command.Owner, command.Reference));
            if (existing is not null) return HoldDto.From(existing);
            var hold = Hold.Place(file.Id, command.FileVersion, command.Owner, command.Reference, command.Reason, command.Legal, caller.UserId, caller.Now);
            store.Add(hold);
            file.Noted(StorageEventTypes.HoldPlaced, caller.UserId, caller.Now, HoldEvents.Detail(hold));
            await store.SaveAsync(ct);
            return HoldDto.From(hold);
        }
        catch (DomainException e) { return Result<HoldDto>.Invalid(new ValidationError(e.Message)); }
    }
}

/// <summary>Releases one hold (<c>storage.lifecycle</c> or a Storage admin; a legal hold needs <c>storage.legal-holds</c> or a Storage admin).</summary>
public sealed record ReleaseHoldCommand(Guid Id) : ICommand<Result>;

public sealed class ReleaseHoldHandler(IStorageStore store, StorageCaller caller) : ICommandHandler<ReleaseHoldCommand, Result>
{
    public async ValueTask<Result> Handle(ReleaseHoldCommand command, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct)) return Result.Forbidden(StorageMessages.Denied);
        var hold = await store.HoldAsync(command.Id, ct);
        if (hold is null) return Result.NotFound("The hold does not exist (any more).");
        if (hold.Legal && !await HoldEvents.MayReleaseLegalAsync(caller, ct)) return Result.Forbidden("Only those who may release legal holds can release this one.");
        await HoldEvents.ReleaseAsync(store, [hold], caller, ct);
        return Result.Success();
    }
}

/// <summary>
/// Releases every hold an owner placed for a reference (a post unpublished, a snapshot expired), on any file. Legal holds
/// are left unless the caller may release them. Answers how many were released.
/// </summary>
public sealed record ReleaseHoldsCommand(string Owner, string Reference) : ICommand<Result<int>>;

public sealed class ReleaseHoldsHandler(IStorageStore store, StorageCaller caller) : ICommandHandler<ReleaseHoldsCommand, Result<int>>
{
    public async ValueTask<Result<int>> Handle(ReleaseHoldsCommand command, CancellationToken ct)
    {
        if (!await caller.ManagesLifecycleAsync(ct)) return Result<int>.Forbidden(StorageMessages.Denied);
        string owner, reference;
        try
        {
            owner = Hold.NormalizeOwner(command.Owner);
            reference = Hold.NormalizeReference(command.Reference);
        }
        catch (DomainException e) { return Result<int>.Invalid(new ValidationError(e.Message)); }
        var holds = await store.HoldsByReferenceAsync(owner, reference, ct);
        var legal = await HoldEvents.MayReleaseLegalAsync(caller, ct);
        var released = holds.Where(h => !h.Legal || legal).ToList();
        await HoldEvents.ReleaseAsync(store, released, caller, ct);
        return released.Count;
    }
}

/// <summary>Why an item cannot go away: it is held, or (a folder) something below it is.</summary>
public static class HoldGuard
{
    public static string Kept(string name) => $"'{name}' is on hold: it cannot be deleted until its holds are released.";
    public static string KeptBelow(string name) => $"'{name}' holds a file that is on hold: it cannot be deleted until those holds are released.";
    public static string VersionKept(string name, int number) => $"Version {number} of '{name}' is on hold: it cannot be deleted.";

    /// <summary>The reason the item cannot be deleted or purged, or null when nothing holds it.</summary>
    public static async Task<string?> WhyKeptAsync(IStorageStore store, Item item, CancellationToken ct)
    {
        if (!item.IsFolder) return (await store.HoldsOfAsync([item.Id], ct)).Count > 0 ? Kept(item.Name) : null;
        return await store.AnyHeldBelowAsync(item, ct) ? KeptBelow(item.Name) : null;
    }
}

internal static class HoldEvents
{
    public static string Detail(Hold hold) =>
        hold.FileVersion is { } v ? $"{hold.Owner} {hold.Reference} v{v}" : $"{hold.Owner} {hold.Reference}";

    public static async Task<bool> MayReleaseLegalAsync(StorageCaller caller, CancellationToken ct) =>
        await caller.IsAdminAsync(ct) || await caller.HasPermissionAsync(StoragePermissions.LegalHolds, ct);

    public static async Task ReleaseAsync(IStorageStore store, IReadOnlyList<Hold> holds, StorageCaller caller, CancellationToken ct)
    {
        if (holds.Count == 0) return;
        var files = (await store.ItemsAsync(holds.Select(h => h.ItemId).Distinct().ToArray(), ct)).ToDictionary(i => i.Id);
        foreach (var hold in holds)
        {
            store.Remove(hold);
            if (files.TryGetValue(hold.ItemId, out var file)) file.Noted(StorageEventTypes.HoldReleased, caller.UserId, caller.Now, Detail(hold));
        }
        await store.SaveAsync(ct);
    }
}
