using soft.square.net.WebApi.Modules.Storage.UseCases.Placement;
using System.Text;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Office;

// The editing half of the WOPI host: locks, saves (PutFile), Save As (PutRelativeFile) and rename. WOPI answers some
// refusals with headers the editor reads (409 with the current lock, X-WOPI-ValidRelativeTarget, ...), so these use
// cases return an answer describing the outcome, and the endpoints turn it into WOPI's status and headers. Rights are
// evaluated again on every call, for the token's user.

/// <summary>The WOPI lock operations (X-WOPI-Override LOCK, with X-WOPI-OldLock: UnlockAndRelock).</summary>
public enum WopiLockOperation { Lock, UnlockAndRelock, Unlock, RefreshLock, GetLock }

/// <summary>
/// A lock operation's answer: <see cref="Granted"/>, or refused (409) with the file's current lock in <see cref="Lock"/>
/// ("" when it has none) and why. GetLock is always granted, with the current lock.
/// </summary>
public sealed record WopiLockAnswer(bool Granted, string Lock, string? Reason = null);

public sealed record WopiLockCommand(Guid Id, string? Token, WopiLockOperation Operation, string? Lock, string? OldLock = null)
    : ICommand<Result<WopiLockAnswer>>;

public sealed class WopiLockHandler(WopiAccess wopi, IStorageStore store, StorageCaller caller) : ICommandHandler<WopiLockCommand, Result<WopiLockAnswer>>
{
    private const string LockedElsewhere = "The file is locked by another editing session.";

    public async ValueTask<Result<WopiLockAnswer>> Handle(WopiLockCommand command, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(command.Id, command.Token, ct);
        if (!opened.IsSuccess) return opened.As<WopiLockAnswer>();
        var file = opened.Value;
        var now = caller.Now;
        var current = await store.WopiLockAsync(file.Item.Id, ct);
        var held = current is not null && !current.IsExpired(now) ? current : null;
        var value = command.Lock ?? "";

        if (command.Operation == WopiLockOperation.GetLock) return new WopiLockAnswer(true, held?.Value ?? "");
        if (value.Length is 0 or > WopiLock.LockLength)
            return Result<WopiLockAnswer>.Invalid(new ValidationError("X-WOPI-Lock must have 1 to 1024 characters."));

        switch (command.Operation)
        {
            case WopiLockOperation.Lock:
                if (!file.CanWrite) return new WopiLockAnswer(false, held?.Value ?? "", "The user may not edit this file.");
                if (held is not null)
                {
                    if (held.Value != value) return new WopiLockAnswer(false, held.Value, LockedElsewhere);
                    held.Refresh(now); // locking again with the same id: WOPI says refresh it
                    await store.SaveAsync(ct);
                    return new WopiLockAnswer(true, value);
                }
                if (current is not null)
                {
                    current.Replace(value, file.Ticket.UserId, now); // an expired lock: a new editing session
                    await store.SaveAsync(ct);
                    return new WopiLockAnswer(true, value);
                }
                if (await store.TryAddWopiLockAsync(WopiLock.Take(file.Item.Id, value, file.Ticket.UserId, now), ct))
                    return new WopiLockAnswer(true, value);
                // Another request locked it at the same moment: the same session (granted) or another one.
                var winner = await store.WopiLockAsync(file.Item.Id, ct);
                return winner?.IsHeldBy(value, now) == true ? new WopiLockAnswer(true, value) : new WopiLockAnswer(false, winner?.Value ?? "", LockedElsewhere);

            case WopiLockOperation.UnlockAndRelock:
                if (held is null || held.Value != command.OldLock) return new WopiLockAnswer(false, held?.Value ?? "", LockedElsewhere);
                held.Replace(value, file.Ticket.UserId, now);
                await store.SaveAsync(ct);
                return new WopiLockAnswer(true, value);

            case WopiLockOperation.Unlock:
                if (held is null || held.Value != value) return new WopiLockAnswer(false, held?.Value ?? "", held is null ? "The file is not locked." : LockedElsewhere);
                store.Remove(held); // the editing session ends: its working version is closed with it
                await store.SaveAsync(ct);
                return new WopiLockAnswer(true, "");

            case WopiLockOperation.RefreshLock:
                if (held is null || held.Value != value) return new WopiLockAnswer(false, held?.Value ?? "", held is null ? "The file is not locked." : LockedElsewhere);
                held.Refresh(now);
                await store.SaveAsync(ct);
                return new WopiLockAnswer(true, value);

            default:
                return Result<WopiLockAnswer>.Invalid(new ValidationError("Unknown lock operation."));
        }
    }
}

/// <summary>What became of a save: saved, or refused for one of WOPI's reasons (each its own status).</summary>
public enum WopiSaveOutcome
{
    Saved,
    /// <summary>409 with X-WOPI-Lock: the file is locked by another session, or not locked at all (and not empty).</summary>
    LockMismatch,
    /// <summary>409, Collabora's 1010: the file changed since the editor loaded it (someone uploaded a new version).</summary>
    Stale,
    /// <summary>413.</summary>
    TooLarge,
}

/// <summary>
/// A save's answer. When saved: the file's new <see cref="Version"/> and <see cref="LastModifiedTime"/> (the editor
/// sends the latter back with its next save, to detect a change made meanwhile).
/// </summary>
public sealed record WopiSaveAnswer(WopiSaveOutcome Outcome, string Lock = "", string? Version = null, string? LastModifiedTime = null);

/// <summary>
/// WOPI PutFile: the editor saves the document. Write data on the file. The editing session's first save makes a new
/// version; its autosaves (<paramref name="Autosave"/>) then overwrite that version, and a save the user asked for
/// closes it, so the next save makes a new one. <paramref name="Timestamp"/> is the LastModifiedTime the editor last
/// saw (Collabora's X-COOL-WOPI-Timestamp; null: save whatever happened meanwhile).
/// </summary>
public sealed record PutWopiFileCommand(Guid Id, string? Token, string? Lock, Stream Data, long Length, bool Autosave, string? Timestamp)
    : ICommand<Result<WopiSaveAnswer>>;

public sealed class PutWopiFileHandler(WopiAccess wopi, IStorageStore store, StorageCaller caller, WopiWrites writes)
    : ICommandHandler<PutWopiFileCommand, Result<WopiSaveAnswer>>
{
    public async ValueTask<Result<WopiSaveAnswer>> Handle(PutWopiFileCommand command, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(command.Id, command.Token, ct);
        if (!opened.IsSuccess) return opened.As<WopiSaveAnswer>();
        var file = opened.Value;
        if (!file.CanWrite) return Result<WopiSaveAnswer>.Forbidden(StorageMessages.Denied);
        if (writes.TooLarge(command.Length)) return new WopiSaveAnswer(WopiSaveOutcome.TooLarge);

        var now = OfficeFiles.Now(caller);
        var current = await store.WopiLockAsync(file.Item.Id, ct);
        var held = current is not null && !current.IsExpired(now) ? current : null;
        // WOPI: an unlocked file may be written only while it is empty (a new document's first save).
        if (held is null ? file.Version.Size != 0 : held.Value != command.Lock)
            return new WopiSaveAnswer(WopiSaveOutcome.LockMismatch, held?.Value ?? "");
        if (command.Timestamp is { Length: > 0 } seen && seen != OfficeFiles.Modified(file.Version))
            return new WopiSaveAnswer(WopiSaveOutcome.Stale, held?.Value ?? "");

        var quota = await writes.QuotaAsync(command.Length, ct);
        if (!quota.IsSuccess) return quota.As<WopiSaveAnswer>();

        var item = file.Item;
        var user = file.Ticket.UserId;
        var contentType = file.Version.ContentType ?? OfficeFiles.ContentType(item.Name);
        // A version another module holds (a published post pins it, a legal hold keeps it) is never overwritten in
        // place: the save makes a new version instead.
        var inPlace = held is not null && held.Overwrites(item.CurrentVersion)
            && !(await store.HoldsOfAsync([item.Id], ct)).Any(h => h.Keeps(item.CurrentVersion));
        // The unit's and the person's quotas: an in-place save changes the version's size, a new version counts whole.
        var charged = await writes.ChargeFileAsync(item, user, inPlace ? command.Length - file.Version.Size : command.Length, inPlace ? 0 : 1, ct);
        if (!charged.IsSuccess) return charged.As<WopiSaveAnswer>();
        var written = await writes.WriteAsync(command.Data, command.Length, contentType, now, ct);
        try
        {
            if (inPlace)
            {
                var replaced = item.RewriteCurrentVersion(written.Key, command.Length, user, now, written.Scan);
                foreach (var blob in await store.BlobsAsync([replaced], ct)) blob.Release();
            }
            else
            {
                item.AddVersion(FileVersion.Create(written.Key, command.Length, contentType, user, now), user, now, written.Scan);
            }
            held?.Saved(item.CurrentVersion, checkpoint: !command.Autosave, now);
            store.Add(written.Blob);
            await store.SaveAsync(ct);
        }
        catch
        {
            await writes.DiscardAsync(written);
            throw;
        }
        writes.Saved(written);
        var version = item.Current!;
        return new WopiSaveAnswer(WopiSaveOutcome.Saved, held?.Value ?? "", OfficeFiles.VersionOf(item, version), OfficeFiles.Modified(version));
    }
}

/// <summary>What became of a Save As.</summary>
public enum WopiRelativeOutcome
{
    Created,
    /// <summary>409 with X-WOPI-ValidRelativeTarget: the name is taken and the editor did not ask to overwrite.</summary>
    NameTaken,
    /// <summary>409 with X-WOPI-Lock: the file to overwrite is being edited.</summary>
    Locked,
    /// <summary>400: not a valid name.</summary>
    InvalidName,
    /// <summary>413.</summary>
    TooLarge,
}

/// <summary>
/// A Save As answer. Created: the new file's <see cref="Name"/>, and <see cref="Url"/>, its WOPI address with an access
/// token for the same user, which the editor continues with.
/// </summary>
public sealed record WopiRelativeAnswer(WopiRelativeOutcome Outcome, string? Name = null, Uri? Url = null, string? ValidTarget = null,
    string Lock = "", string? Reason = null, string? LastModifiedTime = null);

/// <summary>
/// WOPI PutRelativeFile (Save As, and the editor's exports): a new file next to this one (Create files on the folder),
/// named by <paramref name="SuggestedTarget"/> (a name or just an extension: the host picks a free name) or by
/// <paramref name="RelativeTarget"/> (exactly that name; an existing file is overwritten only with
/// <paramref name="Overwrite"/>, as a new version, with Write data on it). The names are UTF-7, as WOPI sends them.
/// </summary>
public sealed record PutRelativeWopiFileCommand(Guid Id, string? Token, string? SuggestedTarget, string? RelativeTarget, bool Overwrite,
    Stream Data, long Length) : ICommand<Result<WopiRelativeAnswer>>;

public sealed class PutRelativeWopiFileHandler(WopiAccess wopi, IStorageStore store, StorageCaller caller, WopiWrites writes, IOfficeTickets tickets,
    IOptions<StorageOptions> options) : ICommandHandler<PutRelativeWopiFileCommand, Result<WopiRelativeAnswer>>
{
    public async ValueTask<Result<WopiRelativeAnswer>> Handle(PutRelativeWopiFileCommand command, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(command.Id, command.Token, ct);
        if (!opened.IsSuccess) return opened.As<WopiRelativeAnswer>();
        var file = opened.Value;
        if ((command.SuggestedTarget is null) == (command.RelativeTarget is null))
            return Result<WopiRelativeAnswer>.Invalid(new ValidationError("Send exactly one of X-WOPI-SuggestedTarget and X-WOPI-RelativeTarget."));
        if (file.Parent is not { } folder || !file.CanCreateBeside) return Result<WopiRelativeAnswer>.Forbidden(StorageMessages.Denied);
        if (writes.TooLarge(command.Length)) return new WopiRelativeAnswer(WopiRelativeOutcome.TooLarge);

        var now = OfficeFiles.Now(caller);
        Item? target = null;
        string name;
        if (command.SuggestedTarget is { } suggested)
        {
            var wanted = OfficeFiles.HeaderName(suggested);
            if (wanted.StartsWith('.')) wanted = OfficeFiles.Stem(file.Item.Name) + wanted; // only an extension: this file's name with it
            if (!OfficeFiles.TryName(wanted, out var valid)) return new WopiRelativeAnswer(WopiRelativeOutcome.InvalidName, Reason: "Not a valid file name.");
            var free = await FreeNames.FindAsync(store, folder.Id, valid, numberIfTaken: true, (n, i) => ItemNames.Numbered(n, i, isFolder: false), ct);
            if (free is null) return Result<WopiRelativeAnswer>.Conflict(StorageMessages.NameTaken(valid));
            name = free;
        }
        else
        {
            if (!OfficeFiles.TryName(OfficeFiles.HeaderName(command.RelativeTarget!), out name))
                return new WopiRelativeAnswer(WopiRelativeOutcome.InvalidName, Reason: "Not a valid file name.");
            target = await store.ChildByNameAsync(folder.Id, name, ct);
            if (target is not null && (!command.Overwrite || target.IsFolder))
            {
                var free = await FreeNames.FindAsync(store, folder.Id, name, numberIfTaken: true, (n, i) => ItemNames.Numbered(n, i, isFolder: false), ct);
                return new WopiRelativeAnswer(WopiRelativeOutcome.NameTaken, ValidTarget: free, Reason: StorageMessages.NameTaken(name));
            }
            if (target is not null)
            {
                if (target.Id == file.Item.Id) return new WopiRelativeAnswer(WopiRelativeOutcome.NameTaken, ValidTarget: null, Reason: "Save As cannot overwrite the open file.");
                var rights = await caller.RightsOfAsync(file.Ticket.UserId, [.. file.Chain.Take(file.Chain.Count - 1), target], ct);
                if (!rights.HasFlag(StorageRights.CreateFiles)) return Result<WopiRelativeAnswer>.Forbidden(StorageMessages.Denied);
                if (await store.WopiLockAsync(target.Id, ct) is { } locked && !locked.IsExpired(now))
                    return new WopiRelativeAnswer(WopiRelativeOutcome.Locked, Lock: locked.Value, Reason: "The file is open in the editor.");
            }
        }

        var quota = await writes.QuotaAsync(command.Length, ct);
        if (!quota.IsSuccess) return quota.As<WopiRelativeAnswer>();

        var user = file.Ticket.UserId;
        var contentType = OfficeFiles.ContentType(name);
        var charged = target is not null
            ? await writes.ChargeFileAsync(target, user, command.Length, 1, ct)
            : await writes.ChargeNewFileAsync([.. file.Chain.Take(file.Chain.Count - 1)], user, command.Length, ct);
        if (!charged.IsSuccess) return charged.As<WopiRelativeAnswer>();
        var written = await writes.WriteAsync(command.Data, command.Length, contentType, now, ct);
        try
        {
            var version = FileVersion.Create(written.Key, command.Length, contentType, user, now);
            if (target is not null)
            {
                target.AddVersion(version, user, now, written.Scan);
            }
            else
            {
                target = Item.CreateFile(folder, name, user, version, now, written.Scan);
                store.Add(target);
            }
            store.Add(written.Blob);
            await store.SaveAsync(ct);
        }
        catch
        {
            await writes.DiscardAsync(written);
            throw;
        }
        writes.Saved(written);

        // The editor continues with the new file: the same user and session, the new file's token.
        var ticket = file.Ticket with { ItemId = target.Id };
        var token = tickets.Protect(ticket, options.Value.Office.TokenLifetime);
        var url = new Uri(tickets.WopiSource(ticket.TenantId, target.Id).AbsoluteUri + "?access_token=" + Uri.EscapeDataString(token));
        return new WopiRelativeAnswer(WopiRelativeOutcome.Created, target.Name, url, LastModifiedTime: OfficeFiles.Modified(target.Current!));
    }
}

/// <summary>What became of a rename.</summary>
public enum WopiRenameOutcome
{
    Renamed,
    /// <summary>409 with X-WOPI-Lock.</summary>
    Locked,
    /// <summary>400 with X-WOPI-InvalidFileNameError.</summary>
    InvalidName,
}

/// <summary>A rename's answer: the new <see cref="Name"/> without its extension, as WOPI wants it back.</summary>
public sealed record WopiRenameAnswer(WopiRenameOutcome Outcome, string? Name = null, string Lock = "", string? Reason = null,
    string? LastModifiedTime = null);

/// <summary>
/// WOPI RenameFile: the file gets <paramref name="RequestedName"/> (UTF-7, without the extension, which stays). The
/// same right as a rename in the explorer: Delete on the file, or Delete children on its folder.
/// </summary>
public sealed record RenameWopiFileCommand(Guid Id, string? Token, string? Lock, string? RequestedName) : ICommand<Result<WopiRenameAnswer>>;

public sealed class RenameWopiFileHandler(WopiAccess wopi, IStorageStore store, StorageCaller caller) : ICommandHandler<RenameWopiFileCommand, Result<WopiRenameAnswer>>
{
    public async ValueTask<Result<WopiRenameAnswer>> Handle(RenameWopiFileCommand command, CancellationToken ct)
    {
        var opened = await wopi.OpenAsync(command.Id, command.Token, ct);
        if (!opened.IsSuccess) return opened.As<WopiRenameAnswer>();
        var file = opened.Value;
        if (!file.CanRename) return Result<WopiRenameAnswer>.Forbidden(StorageMessages.Denied);
        var now = caller.Now;
        if (await store.WopiLockAsync(file.Item.Id, ct) is { } held && !held.IsExpired(now) && held.Value != command.Lock)
            return new WopiRenameAnswer(WopiRenameOutcome.Locked, Lock: held.Value, Reason: "The file is locked by another editing session.");

        var stem = OfficeFiles.HeaderName(command.RequestedName ?? "").Trim();
        var extension = ItemNames.Extension(file.Item.Name);
        if (!OfficeFiles.TryName(extension is null ? stem : $"{stem}.{extension}", out var name))
            return new WopiRenameAnswer(WopiRenameOutcome.InvalidName, Reason: "Not a valid file name.");
        if (file.Parent is { } folder && await store.ChildByNameAsync(folder.Id, name, ct) is { } other && other.Id != file.Item.Id)
            return new WopiRenameAnswer(WopiRenameOutcome.InvalidName, Reason: StorageMessages.NameTaken(name));

        file.Item.Rename(name, file.Ticket.UserId, now);
        await store.SaveAsync(ct);
        return new WopiRenameAnswer(WopiRenameOutcome.Renamed, OfficeFiles.Stem(file.Item.Name), LastModifiedTime: OfficeFiles.Modified(file.Version));
    }
}

/// <summary>Writing the editor's bytes: size and quota checks, one blob per save, and its cleanup when the save fails.</summary>
public sealed class WopiWrites(IStorageStore store, IBlobStores stores, IFileScanner scanner, IStorageWork work, ITenantContext tenant,
    IOptions<StorageOptions> options, Quotas.QuotaGate? quota = null)
{
    /// <summary>The unit's and the person's quotas for a save of <paramref name="file"/> (see <see cref="Quotas.QuotaGate.ChargeFileAsync"/>).</summary>
    public Task<Result> ChargeFileAsync(Item file, string user, long bytes, int versions, CancellationToken ct) =>
        quota is null ? Task.FromResult(Result.Success()) : quota.ChargeFileAsync(file, user, bytes, versions, ct);

    /// <summary>The same for a new file in the folder at the end of <paramref name="folderChain"/>.</summary>
    public Task<Result> ChargeNewFileAsync(IReadOnlyList<Item> folderChain, string user, long bytes, CancellationToken ct) =>
        quota is null ? Task.FromResult(Result.Success()) : quota.ChargeNewFilesAsync(folderChain, user, bytes, 1, ct);

    public sealed record Written(string Key, string Location, Blob Blob, ScanStatus Scan);

    public bool TooLarge(long length) => length > Math.Min(options.Value.Office.MaxFileSize, options.Value.MaxFileSize);

    /// <summary>Whether the tenant's quota leaves room for <paramref name="length"/> more bytes.</summary>
    public async Task<Result> QuotaAsync(long length, CancellationToken ct)
    {
        if ((await store.PlacementAsync(options.Value, tenant.Required.Id, ct)).Limit is not { } quota) return Result.Success();
        var usage = await store.UsageAsync(ct);
        // The quota is a hard stop for the editor too; WOPI has no "insufficient storage" answer of its own.
        return usage.Used + usage.Pending + length > quota ? Result.Error(StorageMessages.QuotaExceeded(quota)) : Result.Success();
    }

    public async Task<Written> WriteAsync(Stream data, long length, string contentType, DateTimeOffset now, CancellationToken ct)
    {
        var tenantId = tenant.Required.Id;
        var location = BlobLocations.Of(await store.PlacementAsync(options.Value, tenantId, ct));
        var key = Blob.NewKey(tenantId, now);
        await BlobWrites.PutAsync(stores.Get(location), key, contentType, data, length, ct);
        // With a scanner the new bytes wait for it, as an upload's do.
        var scan = scanner.Enabled ? ScanStatus.Pending : ScanStatus.Clean;
        return new Written(key, location, Blob.Create(key, location, length, now, scan == ScanStatus.Pending), scan);
    }

    /// <summary>The save failed after the bytes were written: they are no file's, delete them.</summary>
    public async Task DiscardAsync(Written written)
    {
        try { await stores.Get(written.Location).DeleteAsync(written.Key, CancellationToken.None); }
        catch { /* an orphan in the store; the failure that got here is the one to report */ }
    }

    /// <summary>After the save: the scanner, if any, has work.</summary>
    public void Saved(Written written)
    {
        if (written.Scan == ScanStatus.Pending) work.Notify(tenant.Required.Id);
    }
}
