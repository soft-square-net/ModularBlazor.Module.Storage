using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Withdrawals;

/// <summary>
/// A withdrawal (takedown) of a file or of one version (<see cref="Version"/>). <see cref="Reason"/> is <c>legal</c>,
/// <c>rights</c> or <c>editorial</c>. <see cref="Note"/> of a legal withdrawal is only shown to those who may release
/// legal holds (null for the others). <see cref="ReinstatedAt"/> is set once it ended.
/// </summary>
public sealed record WithdrawalDto(Guid Id, int? Version, string Reason, string? Note, string By, DateTimeOffset At, DateTimeOffset? ReinstatedAt,
    string? ReinstatedBy)
{
    public bool Active => ReinstatedAt is null;

    public static WithdrawalDto From(Withdrawal w, bool showLegalNote) =>
        new(w.Id, w.FileVersion, WithdrawalReasons.Name(w.Reason), w.Reason != WithdrawalReason.Legal || showLegalNote ? w.Note : null, w.By, w.At,
            w.ReinstatedAt, w.ReinstatedBy);
}

/// <summary>The short state the Explorer shows on a file: its current version is withdrawn, why and since when.</summary>
public sealed record WithdrawnState(string Reason, DateTimeOffset At, int? Version)
{
    public static WithdrawnState? Of(Item item) =>
        item.CurrentWithdrawal is { } w ? new WithdrawnState(WithdrawalReasons.Name(w.Reason), w.At, w.FileVersion) : null;
}

public static class WithdrawalReasons
{
    public const string Legal = "legal";
    public const string Rights = "rights";
    public const string Editorial = "editorial";

    public static string Name(WithdrawalReason reason) => reason switch
    {
        WithdrawalReason.Legal => Legal,
        WithdrawalReason.Rights => Rights,
        _ => Editorial
    };

    public static bool TryParse(string? value, out WithdrawalReason reason)
    {
        reason = default;
        switch (value?.Trim().ToLowerInvariant())
        {
            case Legal: reason = WithdrawalReason.Legal; return true;
            case Rights: reason = WithdrawalReason.Rights; return true;
            case Editorial: reason = WithdrawalReason.Editorial; return true;
            default: return false;
        }
    }
}

/// <summary>Who may withdraw, reinstate, and read legal notes.</summary>
internal static class WithdrawalRights
{
    /// <summary>The owner of the evidence holds legal withdrawals place.</summary>
    public const string HoldOwner = "storage";

    public static async Task<bool> MayWithdrawAsync(StorageCaller caller, CancellationToken ct) =>
        await caller.IsAdminAsync(ct) || await caller.HasPermissionAsync(StoragePermissions.Withdraw, ct);

    public static async Task<bool> MayHandleLegalAsync(StorageCaller caller, CancellationToken ct) =>
        await caller.IsAdminAsync(ct) || await caller.HasPermissionAsync(StoragePermissions.LegalHolds, ct);
}

/// <summary>
/// Withdraws a file (<see cref="Version"/> null: every version) or one version (<c>storage.withdraw</c> or a Storage
/// admin; no access list is read). From then on every route answers 410 Gone without caching, the withdrawn versions'
/// renditions and thumbnails are deleted, and pickers and the office editor refuse them. A <c>legal</c> withdrawal also
/// places a legal hold on the bytes (owner <c>storage</c>), so they are kept as evidence. Raises
/// <c>storage.file-withdrawn.v1</c>.
/// </summary>
public sealed record WithdrawCommand(Guid ItemId, int? Version, string Reason, string? Note) : ICommand<Result<WithdrawalDto>>;

public sealed class WithdrawHandler(IStorageStore store, StorageCaller caller, WithdrawnFiles files) : ICommandHandler<WithdrawCommand, Result<WithdrawalDto>>
{
    public async ValueTask<Result<WithdrawalDto>> Handle(WithdrawCommand command, CancellationToken ct)
    {
        if (!await WithdrawalRights.MayWithdrawAsync(caller, ct)) return Result<WithdrawalDto>.Forbidden(StorageMessages.Denied);
        if (!WithdrawalReasons.TryParse(command.Reason, out var reason))
            return Result<WithdrawalDto>.Invalid(new ValidationError("The reason is legal, rights or editorial."));
        var chain = await store.ChainAsync(command.ItemId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted)) return Result<WithdrawalDto>.NotFound(StorageMessages.NotFound);
        var file = chain[^1];
        if (file.IsFolder) return Result<WithdrawalDto>.Invalid(new ValidationError("A folder cannot be withdrawn; withdraw its files."));
        if (command.Version is { } number && file.Versions.All(v => v.Number != number))
            return Result<WithdrawalDto>.NotFound($"'{file.Name}' has no version {number}.");
        Withdrawal withdrawal;
        try
        {
            withdrawal = file.Withdraw(command.Version, reason, command.Note, caller.UserId, caller.Now);
            if (reason == WithdrawalReason.Legal)
            {
                var hold = Hold.Place(file.Id, command.Version, WithdrawalRights.HoldOwner, withdrawal.HoldReference, "Legal withdrawal: kept as evidence.",
                    legal: true, caller.UserId, caller.Now);
                store.Add(hold);
                file.Noted(StorageEventTypes.HoldPlaced, caller.UserId, caller.Now, $"{hold.Owner} {hold.Reference}{(hold.FileVersion is { } v ? $" v{v}" : "")}");
            }
        }
        catch (DomainException e) { return Result<WithdrawalDto>.Conflict(e.Message); }
        await store.SaveAsync(ct);
        await files.DropServedCopiesAsync(file, ct);
        return WithdrawalDto.From(withdrawal, await WithdrawalRights.MayHandleLegalAsync(caller, ct));
    }
}

/// <summary>
/// Ends the active withdrawal of the file (<see cref="Version"/> null) or of that version (<c>storage.withdraw</c> or a
/// Storage admin; a legal one also needs <c>storage.legal-holds</c>): the versions may be served again, a legal one's
/// evidence hold is released, thumbnails come back. Published posts are not changed: putting the file back is a
/// person's decision. Raises <c>storage.file-reinstated.v1</c>.
/// </summary>
public sealed record ReinstateCommand(Guid ItemId, int? Version) : ICommand<Result<WithdrawalDto>>;

public sealed class ReinstateHandler(IStorageStore store, StorageCaller caller, WithdrawnFiles files) : ICommandHandler<ReinstateCommand, Result<WithdrawalDto>>
{
    public async ValueTask<Result<WithdrawalDto>> Handle(ReinstateCommand command, CancellationToken ct)
    {
        if (!await WithdrawalRights.MayWithdrawAsync(caller, ct)) return Result<WithdrawalDto>.Forbidden(StorageMessages.Denied);
        var chain = await store.ChainAsync(command.ItemId, ct);
        if (chain is null || chain.Any(i => i.IsDeleted)) return Result<WithdrawalDto>.NotFound(StorageMessages.NotFound);
        var file = chain[^1];
        if (file.IsFolder) return Result<WithdrawalDto>.Invalid(new ValidationError("A folder is never withdrawn."));
        var active = file.Withdrawals.FirstOrDefault(w => w.IsActive && w.FileVersion == command.Version);
        var legal = await WithdrawalRights.MayHandleLegalAsync(caller, ct);
        if (active is { Reason: WithdrawalReason.Legal } && !legal)
            return Result<WithdrawalDto>.Forbidden("Only those who may release legal holds can reinstate a file withdrawn for legal reasons.");
        Withdrawal ended;
        try { ended = file.Reinstate(command.Version, caller.UserId, caller.Now); }
        catch (DomainException e) { return Result<WithdrawalDto>.Conflict(e.Message); }
        if (ended.Reason == WithdrawalReason.Legal)
        {
            foreach (var hold in await store.HoldsByReferenceAsync(WithdrawalRights.HoldOwner, ended.HoldReference, ct))
            {
                store.Remove(hold);
                file.Noted(StorageEventTypes.HoldReleased, caller.UserId, caller.Now, $"{hold.Owner} {hold.Reference}{(hold.FileVersion is { } v ? $" v{v}" : "")}");
            }
        }
        await store.SaveAsync(ct);
        await files.RestoreThumbnailsAsync(file, ct);
        return WithdrawalDto.From(ended, legal);
    }
}

/// <summary>
/// A file's withdrawals, newest first, the ended ones too: for callers who may withdraw (or manage the lifecycle), and
/// for those who may read the file's attributes. The note of a legal withdrawal is only shown to those who may release
/// legal holds.
/// </summary>
public sealed record GetWithdrawalsQuery(Guid ItemId) : IQuery<Result<IReadOnlyList<WithdrawalDto>>>;

public sealed class GetWithdrawalsHandler(IStorageStore store, ItemAccess access, StorageCaller caller)
    : IQueryHandler<GetWithdrawalsQuery, Result<IReadOnlyList<WithdrawalDto>>>
{
    public async ValueTask<Result<IReadOnlyList<WithdrawalDto>>> Handle(GetWithdrawalsQuery query, CancellationToken ct)
    {
        Item? file;
        if (await WithdrawalRights.MayWithdrawAsync(caller, ct) || await caller.ManagesLifecycleAsync(ct))
        {
            var chain = await store.ChainAsync(query.ItemId, ct);
            file = chain?[^1];
            if (file is null) return Result<IReadOnlyList<WithdrawalDto>>.NotFound(StorageMessages.NotFound);
        }
        else
        {
            var reached = await access.ReachAsync(query.ItemId, StorageRights.ReadAttributes, ct);
            if (!reached.IsSuccess) return reached.As<IReadOnlyList<WithdrawalDto>>();
            file = reached.Value.Item;
        }
        var legal = await WithdrawalRights.MayHandleLegalAsync(caller, ct);
        return file.Withdrawals.OrderByDescending(w => w.At).Select(w => WithdrawalDto.From(w, legal)).ToList();
    }
}

/// <summary>
/// What a withdrawal does to the copies Storage serves of the bytes: deletes the withdrawn versions' renditions and
/// thumbnails (best effort, after the withdrawal is saved; the sweepers finish what fails), and asks for the thumbnail
/// again on reinstatement. The bytes themselves are never deleted here.
/// </summary>
public sealed class WithdrawnFiles(IStorageStore store, IBlobStores stores, IStorageWork work, ITenantContext tenant, IOptions<StorageOptions> options,
    ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("soft.square.net.WebApi.Modules.Storage.UseCases.Withdrawals");

    public async Task DropServedCopiesAsync(Item file, CancellationToken ct)
    {
        var keys = file.Versions.Where(v => file.IsWithdrawn(v.Number)).Select(v => v.BlobKey).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return;
        try
        {
            foreach (var rendition in await store.RenditionsOfAsync(file.Id, ct))
            {
                if (!keys.Any(k => rendition.Id.StartsWith(k + ".r", StringComparison.Ordinal))) continue;
                await stores.Get(rendition.Location ?? "").DeleteAsync(rendition.Id, ct);
                store.Remove(rendition);
            }
            var again = false;
            foreach (var blob in await store.BlobsAsync([.. keys], ct))
            {
                if (blob.Thumbnail != ThumbnailState.Ready) continue;
                await stores.Get(blob.Location ?? "").DeleteAsync(blob.ThumbnailKey, ct);
                blob.ThumbnailDropped();
                // Another file (a copy) or a version that is not withdrawn still shows these bytes: it gets its thumbnail back.
                var users = await store.FilesWithBlobAsync(blob.Id, ct);
                if (users.Any(f => !f.IsDeleted && f.Current?.BlobKey == blob.Id && !f.IsWithdrawn(f.CurrentVersion)))
                    again |= blob.ThumbnailWanted();
            }
            await store.SaveAsync(ct);
            if (again) work.Notify(tenant.Required.Id);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The routes refuse the withdrawn versions anyway; the rendition sweeper deletes what is left.
            _log.LogWarning(e, "Storage: could not delete every rendition or thumbnail of the withdrawn file {Item}.", file.Id);
        }
    }

    public async Task RestoreThumbnailsAsync(Item file, CancellationToken ct)
    {
        if (file.Current is not { } current || file.IsWithdrawn(current.Number)) return;
        if (!Thumbnails.Supports(current.ContentType, current.Size, options.Value)) return;
        var blob = (await store.BlobsAsync([current.BlobKey], ct)).FirstOrDefault();
        if (blob is null || !blob.ThumbnailWanted()) return;
        await store.SaveAsync(ct);
        work.Notify(tenant.Required.Id);
    }
}
