using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;

[JsonConverter(typeof(JsonStringEnumConverter<ImportStatus>))]
public enum ImportStatus
{
    /// <summary>Waiting for the processor (or for a retry after a failed attempt).</summary>
    Pending,
    /// <summary>The processor is copying the bytes.</summary>
    Running,
    /// <summary>The file is in the folder, its bytes verified.</summary>
    Completed,
    /// <summary>Stopped for good (a checksum mismatch, an expired link, too many attempts). A new ticket starts a new import.</summary>
    Failed
}

/// <summary>How the bytes came in.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ImportMode>))]
public enum ImportMode
{
    /// <summary>The store copied the object itself (S3 CopyObject): both sides use the same connection.</summary>
    ServerSideCopy,
    /// <summary>The module read the source's store and wrote the target's (the connections differ but both are the host's).</summary>
    Streamed,
    /// <summary>The module read the ticket's link (a connection only the source tenant has) and wrote the target's store.</summary>
    Link
}

/// <summary>
/// An import of one file version from another tenant (or another place) by an export ticket: the ticket is one-use (its id is
/// unique among this tenant's imports) and short-lived; the job copies the bytes, a processor round at a time, verifies size and
/// SHA-256 against what the ticket says, and only then makes the file (or a new version of the file with that name) in the
/// target folder. The job is the audit of what came from where and who asked.
/// </summary>
public sealed class ImportJob : AggregateRoot<Guid>, ITenantOwned
{
    public const int NameLength = 255;
    public const int TicketLength = 8000;
    public const int ErrorLength = 300;
    public const int UserIdLength = 128;
    public const int MaxAttempts = 3;

    private ImportJob() { } // EF Core

    public string TenantId { get; set; } = "";
    /// <summary>The ticket's id: an import happens once per ticket.</summary>
    public Guid TicketId { get; private set; }
    public ImportStatus Status { get; private set; }
    public string SourceTenant { get; private set; } = "";
    public Guid SourceItemId { get; private set; }
    public int SourceVersion { get; private set; }
    public string FileName { get; private set; } = "";
    public string ContentType { get; private set; } = "";
    public long Size { get; private set; }
    public string Sha256 { get; private set; } = "";
    /// <summary>The ticket (protected); dropped when the job ends, so no link outlives it.</summary>
    public string? Ticket { get; private set; }
    public Guid FolderId { get; private set; }
    public NameConflict Conflict { get; private set; }
    /// <summary>The unit whose quota holds the reservation (null: the tenant's).</summary>
    public Guid? UnitId { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public ImportMode? Mode { get; private set; }
    /// <summary>The file made (or given a new version) when the job completed.</summary>
    public Guid? ItemId { get; private set; }
    public int Attempts { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }
    /// <summary>Concurrency token: two replicas never run the same job.</summary>
    public int Version { get; private set; }

    public bool IsActive => Status is ImportStatus.Pending or ImportStatus.Running;

    public static ImportJob Start(Guid ticketId, string ticket, string sourceTenant, Guid sourceItemId, int sourceVersion, string fileName, string contentType,
        long size, string sha256, Guid folderId, NameConflict conflict, Guid? unitId, string by, DateTimeOffset now)
    {
        if (size < 0) throw new DomainException("A size cannot be negative.");
        if (ticket.Length > TicketLength) throw new DomainException("The ticket is too long.");
        var who = string.IsNullOrWhiteSpace(by) ? "system" : by.Trim();
        return new ImportJob
        {
            Id = Guid.CreateVersion7(now), TicketId = ticketId, Status = ImportStatus.Pending, Ticket = ticket,
            SourceTenant = sourceTenant, SourceItemId = sourceItemId, SourceVersion = sourceVersion,
            FileName = Common.ItemNames.Require(fileName), ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Trim(),
            Size = size, Sha256 = Blob(sha256), FolderId = folderId, Conflict = conflict, UnitId = unitId,
            RequestedBy = who.Length > UserIdLength ? who[..UserIdLength] : who, CreatedAt = now, UpdatedAt = now
        };
    }

    /// <summary>A processor round took the job.</summary>
    public void Began(DateTimeOffset now)
    {
        if (!IsActive) throw new DomainException("This import has ended.");
        Status = ImportStatus.Running;
        Attempts++;
        UpdatedAt = now;
        Version++;
    }

    /// <summary>An attempt failed in a way worth trying again (the store was down): back to pending, or failed after <see cref="MaxAttempts"/>.</summary>
    public void Retry(string error, DateTimeOffset now)
    {
        if (Attempts >= MaxAttempts) { Fail(error, now); return; }
        Status = ImportStatus.Pending;
        LastError = Trim(error);
        UpdatedAt = now;
        Version++;
    }

    /// <summary>Stopped for good.</summary>
    public void Fail(string error, DateTimeOffset now)
    {
        Status = ImportStatus.Failed;
        LastError = Trim(error);
        Ticket = null;
        FinishedAt = UpdatedAt = now;
        Version++;
    }

    public void Complete(Guid itemId, ImportMode mode, DateTimeOffset now)
    {
        Status = ImportStatus.Completed;
        ItemId = itemId;
        Mode = mode;
        LastError = null;
        Ticket = null;
        FinishedAt = UpdatedAt = now;
        Version++;
    }

    private static string Trim(string error) => error.Length > ErrorLength ? error[..ErrorLength] : error;

    private static string Blob(string sha256) => BlobAggregate.Blob.NormalizeHash(sha256);
}
