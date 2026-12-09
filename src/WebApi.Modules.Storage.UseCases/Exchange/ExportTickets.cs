using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.UseCases.Access;
using soft.square.net.WebApi.Modules.Storage.UseCases.Blobs;
using soft.square.net.WebApi.Modules.Storage.UseCases.Items;

namespace soft.square.net.WebApi.Modules.Storage.UseCases.Exchange;

/// <summary>
/// What an export ticket says about one file version: where its bytes are, how big they are and their SHA-256, and a link to
/// them when the connection is one only the source tenant has. Short-lived (<see cref="ExpiresAt"/>), and for one import: the
/// importing tenant records <see cref="Id"/>, and a second import of the same ticket is refused. Protected (see
/// <see cref="IExportTickets"/>): the holder cannot read or change it, only hand it to the tenant it is for.
/// </summary>
public sealed record ExportTicketData(
    Guid Id,
    string SourceTenant,
    /// <summary>The tenant that may redeem the ticket; null: any tenant of this deployment that holds it.</summary>
    string? ForTenant,
    Guid ItemId,
    int Version,
    string BlobKey,
    /// <summary>The blob's location in the source (<c>connection|bucket|prefix</c>, empty: the module's disk).</summary>
    string Location,
    /// <summary>The source connection is the host's (every tenant resolves it to the same server), so another tenant can read the bytes by itself.</summary>
    bool HostConnection,
    string FileName,
    string ContentType,
    long Size,
    string Sha256,
    /// <summary>A time-limited GET link to the bytes (S3 presigned), when the store has one.</summary>
    string? Url,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt,
    string IssuedBy);

/// <summary>Seals tickets so that only this module (every replica, one key ring) can read or make them.</summary>
public interface IExportTickets
{
    string Protect(ExportTicketData data);

    /// <summary>The ticket's data; null when the text is not a ticket of this module (altered, or made with another key).</summary>
    ExportTicketData? Unprotect(string ticket);
}

/// <summary>A ticket as the caller gets it: hand <see cref="Ticket"/> to the importing side, the rest is for display.</summary>
public sealed record ExportTicketDto(string Ticket, Guid TicketId, Guid ItemId, int Version, string FileName, string ContentType, long Size, string Sha256,
    DateTimeOffset ExpiresAt, string? ForTenant);

/// <summary>
/// Issues an export ticket for a file version (the current one unless <paramref name="Version"/> says otherwise): the caller must be able
/// to read the file (or manage lifecycle, or hold <c>storage.archive-read</c>, as Archiving's service does). The bytes must be clean, not withdrawn and not failing their
/// checksum; a blob without a checksum is read once now to take it, so the ticket always carries one. <paramref name="Lifetime"/> is
/// capped by <see cref="ExchangeSettings.MaxTicketLifetime"/>.
/// </summary>
public sealed record CreateExportTicketCommand(Guid ItemId, int? Version, string? ForTenant, TimeSpan? Lifetime) : ICommand<Result<ExportTicketDto>>;

public sealed class CreateExportTicketHandler(IStorageStore store, ItemAccess access, StorageCaller caller, IBlobStores stores, IExportTickets tickets,
    ITenantContext tenant, IOptions<StorageOptions> options) : ICommandHandler<CreateExportTicketCommand, Result<ExportTicketDto>>
{
    public async ValueTask<Result<ExportTicketDto>> Handle(CreateExportTicketCommand command, CancellationToken ct)
    {
        Item file;
        if (await caller.ManagesLifecycleAsync(ct) || await caller.ReadsForArchiveAsync(ct))
        {
            var chain = await store.ChainAsync(command.ItemId, ct);
            if (chain is null || chain.Any(i => i.IsDeleted)) return Result<ExportTicketDto>.NotFound(StorageMessages.NotFound);
            file = chain[^1];
        }
        else
        {
            var reached = await access.ReachAsync(command.ItemId, StorageRights.Read, ct);
            if (!reached.IsSuccess) return reached.As<ExportTicketDto>();
            file = reached.Value.Item;
        }
        if (file.IsFolder) return Result<ExportTicketDto>.Invalid(new ValidationError("A folder has no bytes: export its files."));

        var number = command.Version ?? file.CurrentVersion;
        var version = file.Versions.FirstOrDefault(v => v.Number == number);
        if (version is null) return Result<ExportTicketDto>.NotFound($"'{file.Name}' has no version {number}.");
        if (file.IsWithdrawn(number)) return Result<ExportTicketDto>.Conflict($"Version {number} of '{file.Name}' is withdrawn: it cannot be exported.");

        var blob = (await store.BlobsAsync([version.BlobKey], ct)).FirstOrDefault();
        if (blob is null) return Result<ExportTicketDto>.NotFound("The bytes of this version are missing.");
        if (blob.Scan != Core.ItemAggregate.ScanStatus.Clean) return Result<ExportTicketDto>.Conflict("The file has not been scanned clean: it cannot be exported yet.");
        if (blob.FixityBroken) return Result<ExportTicketDto>.Conflict("The bytes of this version failed their checksum: it cannot be exported.");
        if (blob.RestoreRequired && !await store.HasReadableRestoreAsync(blob.Id, caller.Now, ct)) return RestoreRequired.Of<ExportTicketDto>(file.Name);
        var blobStore = stores.Get(blob.Location ?? "");
        var now = caller.Now;
        if (blob.Sha256 is null)
        {
            // Older than checksums (or too big to hash when written): read it once now, so the ticket can promise a SHA-256.
            var read = await BlobHashing.HashAsync(blobStore, blob.Id, ct);
            if (read is null) return Result<ExportTicketDto>.NotFound("The bytes of this version are missing from their store.");
            if (read.Value.Length != blob.Size) return Result<ExportTicketDto>.Conflict("The stored bytes are not the size the database says.");
            blob.Hashed(read.Value.Sha256, now);
            blob.FixityPassed(now);
        }

        var settings = options.Value.Exchange;
        var lifetime = command.Lifetime is { } asked && asked > TimeSpan.Zero ? asked : settings.TicketLifetime;
        lifetime = TimeSpan.FromTicks(Math.Min(lifetime.Ticks, settings.MaxTicketLifetime.Ticks));
        if (lifetime < TimeSpan.FromMinutes(1)) lifetime = TimeSpan.FromMinutes(1);

        var location = blob.Location ?? "";
        var connection = BlobLocations.Parse(location).Connection;
        var host = connection.Length == 0 || stores.OriginOf(connection) == ConnectionOrigin.Host;
        string? url = null;
        // Only a connection another tenant cannot read needs a link; a link to a host connection is made too (a fallback), but the
        // importing side prefers reading the store itself.
        try { url = (await blobStore.GetDownloadUrlAsync(blob.Id, file.Name, version.ContentType ?? "application/octet-stream",
            inline: false, lifetime, ct))?.AbsoluteUri; }
        catch (Exception e) when (e is not OperationCanceledException) { url = null; }

        var forTenant = string.IsNullOrWhiteSpace(command.ForTenant) ? null : command.ForTenant.Trim();
        var data = new ExportTicketData(Guid.CreateVersion7(now), tenant.Required.Id, forTenant, file.Id, number, blob.Id, location, host, file.Name,
            version.ContentType ?? "application/octet-stream", blob.Size, blob.Sha256!, url, now, now + lifetime, caller.UserId);
        var ticket = tickets.Protect(data);
        store.Add(StorageEvent.From(new ItemEvent(StorageEventTypes.ExportTicketIssued, file.Id, ItemKind.File, file.Name, file.ParentId, number, caller.UserId, now,
            $"v{number} for {forTenant ?? "any tenant"}, until {data.ExpiresAt:u}")));
        await store.SaveAsync(ct);
        return new ExportTicketDto(ticket, data.Id, file.Id, number, data.FileName, data.ContentType, data.Size, data.Sha256, data.ExpiresAt, forTenant);
    }
}
