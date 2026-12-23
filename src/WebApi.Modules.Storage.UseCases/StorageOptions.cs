using soft.square.net.WebApi.Modules.Storage.UseCases.Office;

namespace soft.square.net.WebApi.Modules.Storage.UseCases;

/// <summary>The module's settings (section "Storage"; defaults in the manifest, overridden by the admin).</summary>
public sealed class StorageOptions
{
    /// <summary>Largest file accepted, in bytes (default 2 GiB).</summary>
    public long MaxFileSize { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Largest picture another module may hand over to be kept (<c>IFileIngestor</c>), in bytes (default 25 MiB).</summary>
    public long IngestMaxBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>
    /// Upload chunk size in bytes (default 8 MiB). An upload may use bigger chunks: S3 needs at least 5 MiB for every
    /// part but the last, and a file is sent in at most <c>UploadSession.MaxParts</c> chunks.
    /// </summary>
    public int ChunkSize { get; set; } = 8 * 1024 * 1024;

    /// <summary>How long an unfinished upload can be resumed.</summary>
    public TimeSpan UploadLifetime { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a download link (presigned or signed by the module) works.</summary>
    public TimeSpan DownloadLinkLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>What <see cref="PublicBaseUrl"/> replaces with the id of the link's tenant.</summary>
    public const string TenantPlaceholder = "{tenant}";

    /// <summary>
    /// The address clients reach the platform's API at (the gateway's), e.g. <c>https://api.example.com</c>, used for the
    /// download links the module signs itself (the local disk) and hands out as absolute URLs: it stands for everything
    /// in front of <c>/api/storage</c>, so it may carry a path prefix. <see cref="TenantPlaceholder"/> becomes the tenant's
    /// id, for tenants addressed by host name (a link opened on another tenant's host is refused). Empty: the links name
    /// the host of the request, which behind a gateway can be an internal one. Presigned (S3) links never use it.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Days an item stays in the recycle bin before the sweeper removes it for good (0: until the bin is emptied).</summary>
    public int RecycleBinDays { get; set; } = 30;

    /// <summary>How often each tenant is swept (bin retention, expired uploads, unused blobs); zero turns the sweeper off.</summary>
    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Days the event feed (GET /events) keeps an event; the sweeper removes older ones.</summary>
    public int EventRetentionDays { get; set; } = 7;

    /// <summary>
    /// How old an event must be before the feed shows it. Saves running at the same moment may commit their events out
    /// of id order; waiting a little lets the slower one land before a reader moves past its id.
    /// </summary>
    public TimeSpan EventDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often each tenant's new files are scanned and given thumbnails (also right after an upload); zero turns it off.</summary>
    public TimeSpan ProcessInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The longest side of a thumbnail, in pixels.</summary>
    public int ThumbnailSize { get; set; } = 320;

    /// <summary>Images bigger than this (bytes) get no thumbnail.</summary>
    public long ThumbnailMaxBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>The virus scanner (section "Storage:ClamAV"): ClamAV's clamd, off until a host is set.</summary>
    public ClamAvSettings ClamAV { get; set; } = new();

    /// <summary>The quota tree (section "Storage:Quotas").</summary>
    public QuotaSettings Quotas { get; set; } = new();

    /// <summary>Checksums and the fixity job (section "Storage:Fixity").</summary>
    public FixitySettings Fixity { get; set; } = new();

    /// <summary>Export tickets and imports by ticket (section "Storage:Exchange").</summary>
    public ExchangeSettings Exchange { get; set; } = new();

    /// <summary>Restore requests for the Deep tier, and the cost report (section "Storage:Restore", "Storage:Costs").</summary>
    public RestoreSettings Restore { get; set; } = new();

    public CostSettings Costs { get; set; } = new();

    /// <summary>The office editor (section "Storage:Office"): Collabora Online over WOPI, off until its address is set.</summary>
    public OfficeSettings Office { get; set; } = new();

    /// <summary>Most items a single copy may create (a folder copies everything below it).</summary>
    public int MaxCopyItems { get; set; } = 10_000;

    /// <summary>Where new blobs go, and the quota, for every tenant that has no entry in <see cref="Tenants"/> (section "Storage:Default").</summary>
    public BlobPlacement Default { get; set; } = new();

    /// <summary>Per tenant id (section "Storage:Tenants:{tenant}"): what differs from <see cref="Default"/>.</summary>
    public Dictionary<string, BlobPlacement> Tenants { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A tenant's placement: its own entry over <see cref="Default"/>, setting by setting.</summary>
    public BlobPlacement PlacementOf(string tenantId)
    {
        if (!Tenants.TryGetValue(tenantId, out var own)) return Default;
        return new BlobPlacement
        {
            Connection = own.Connection ?? Default.Connection,
            Bucket = own.Bucket ?? Default.Bucket,
            Prefix = own.Prefix ?? Default.Prefix,
            Quota = own.Quota ?? Default.Quota,
            KeepVersions = own.KeepVersions ?? Default.KeepVersions,
            KeepVersionDays = own.KeepVersionDays ?? Default.KeepVersionDays,
            Cool = own.Cool ?? Default.Cool,
            Archive = own.Archive ?? Default.Archive
        };
    }
}

/// <summary>
/// Where a tenant's new blobs are written: a named connection (section "Storage:Connections:{name}"; empty or "local": the local
/// disk of "Storage:Local"), a bucket in it and a key prefix; and how many bytes the tenant may keep (0 or empty: no limit).
/// Blobs remember where they were written, so changing this moves only new files.
/// </summary>
public sealed class BlobPlacement
{
    public string? Connection { get; set; }
    public string? Bucket { get; set; }
    public string? Prefix { get; set; }
    public long? Quota { get; set; }

    /// <summary>The version retention: how many versions of a file are kept, the current one included (0 or empty: all).</summary>
    public int? KeepVersions { get; set; }

    /// <summary>The version retention: days an earlier version is kept after a newer one replaced it (0 or empty: for ever).</summary>
    public int? KeepVersionDays { get; set; }

    /// <summary>Where the Cool tier's blobs go (section "...:Cool"); none: files cannot be moved to Cool.</summary>
    public TierPlacement? Cool { get; set; }

    /// <summary>Where the Archive tier's blobs go (section "...:Archive"); none: files cannot be moved to Archive.</summary>
    public TierPlacement? Archive { get; set; }

    /// <summary>Where the Deep tier's blobs go (section "...:Deep"), on a connection whose storage class is GLACIER or DEEP_ARCHIVE (restore needed) or a cheap place read at once; none: files cannot be moved to Deep.</summary>
    public TierPlacement? Deep { get; set; }

    /// <summary>The quota in bytes, or null for none.</summary>
    public long? Limit => Quota is > 0 ? Quota : null;

    /// <summary>Whether the version retention prunes anything.</summary>
    public bool PrunesVersions => KeepVersions is > 0 || KeepVersionDays is > 0;

    /// <summary>The location of a tier's blobs; null when the tier is not configured. Hot is the placement itself.</summary>
    public string? LocationOf(Core.BlobAggregate.StorageTier tier) => tier switch
    {
        Core.BlobAggregate.StorageTier.Hot => Blobs.BlobLocations.Of(this),
        Core.BlobAggregate.StorageTier.Cool => Cool is { } cool ? Blobs.BlobLocations.Of(cool.AsPlacement()) : null,
        Core.BlobAggregate.StorageTier.Archive => Archive is { } archive ? Blobs.BlobLocations.Of(archive.AsPlacement()) : null,
        Core.BlobAggregate.StorageTier.Deep => Deep is { } deep ? Blobs.BlobLocations.Of(deep.AsPlacement()) : null,
        _ => null
    };
}

/// <summary>
/// Where one tier of a tenant keeps its blobs: a named connection (often one with an S3 storage class, see the
/// connection's <c>StorageClass</c>), a bucket and a prefix. Each tier must be a location of its own.
/// </summary>
public sealed class TierPlacement
{
    public string? Connection { get; set; }
    public string? Bucket { get; set; }
    public string? Prefix { get; set; }

    public BlobPlacement AsPlacement() => new() { Connection = Connection, Bucket = Bucket, Prefix = Prefix };
}

/// <summary>
/// ClamAV's daemon (clamd) over TCP, INSTREAM. With a <see cref="Host"/>, every new file waits for its scan before it
/// can be downloaded; without one, files are clean as soon as they are uploaded.
/// </summary>
public sealed class ClamAvSettings
{
    public string? Host { get; set; }
    public int Port { get; set; } = 3310;
    /// <summary>How long one scan may take.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

    public bool Enabled => !string.IsNullOrWhiteSpace(Host);
}

/// <summary>
/// Section "Storage:Quotas": the unit and user quotas. Counters are always kept; limits below the tenant's are only
/// enforced once a tenant switches it on (after a reconcile run has corrected the counters), so a deployment starts in
/// report-only mode.
/// </summary>
public sealed class QuotaSettings
{
    /// <summary>The default for tenants that did not choose: refuse writes that would pass a unit's or user's limit.</summary>
    public bool Enforce { get; set; }

    /// <summary>How often the sweeper reconciles a tenant's counters (report only); zero: never.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The reconcile job corrects drift on its own (otherwise it only reports it, and an admin corrects it).</summary>
    public bool AutoCorrect { get; set; }

    /// <summary>The gateway address of Organization's local read API (<c>{this}/api/organization/local/...</c>); empty: no org tree.</summary>
    public string? OrganizationApiBaseUrl { get; set; }

    /// <summary>How long the org tree is kept before it is read again.</summary>
    public TimeSpan UnitCache { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Section "Storage:Fixity": every blob's SHA-256 is taken when it is written (uploads up to <see cref="HashOnWriteMaxBytes"/>,
/// imports and moves always) or by the job's first pass, then read back every <see cref="Interval"/> and compared. A blob whose
/// bytes changed or are missing is marked, an event goes to the feed, and nothing is deleted.
/// </summary>
public sealed class FixitySettings
{
    /// <summary>Uploads up to this many bytes are read back and hashed when they complete; bigger ones are hashed by the job (default 256 MiB).</summary>
    public long HashOnWriteMaxBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>How often every blob is verified again; zero turns the verification (and the first-pass hashing) off.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromDays(30);

    /// <summary>Blobs hashed or verified in one round at most.</summary>
    public int Batch { get; set; } = 20;

    /// <summary>Bytes read in one round at most (the round stops after the blob that passes it), so a round never saturates the store.</summary>
    public long MaxBytesPerRound { get; set; } = 1024L * 1024 * 1024;
}

/// <summary>Section "Storage:Restore": restores of Deep-tier files (S3 GLACIER / DEEP_ARCHIVE).</summary>
public sealed class RestoreSettings
{
    /// <summary>How many days a restored copy stays available when the request does not say (default 7).</summary>
    public int DefaultDays { get; set; } = 7;

    /// <summary>The most days a request may ask for (default 30).</summary>
    public int MaxDays { get; set; } = 30;

    /// <summary>The speed used when a request names none (Bulk is the cheapest; default Standard).</summary>
    public Core.RestoreAggregate.RestoreSpeed DefaultSpeed { get; set; } = Core.RestoreAggregate.RestoreSpeed.Standard;

    /// <summary>Whether Expedited may be asked for (it costs the most; default off).</summary>
    public bool AllowExpedited { get; set; }

    /// <summary>How often the processor asks the provider whether a restore under way is ready (default 10 minutes).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Requests handled in one round at most.</summary>
    public int Batch { get; set; } = 20;
}

/// <summary>Section "Storage:Costs": the usage snapshots behind the monthly cost report.</summary>
public sealed class CostSettings
{
    /// <summary>Whether the processor takes a snapshot of every scope's bytes per tier once a day (default on). The report needs them.</summary>
    public bool Snapshots { get; set; } = true;

    /// <summary>Days of snapshots kept (default 800, a little over two years).</summary>
    public int KeepDays { get; set; } = 800;
}

/// <summary>Section "Storage:Exchange": the tickets that carry a file version from one tenant to another, and the imports that redeem them.</summary>
public sealed class ExchangeSettings
{
    /// <summary>How long a ticket works unless the request asks for less (default 15 minutes; never more than <see cref="MaxTicketLifetime"/>).</summary>
    public TimeSpan TicketLifetime { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan MaxTicketLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Hosts (<c>host</c> or <c>host:port</c>) a ticket's link may point at, besides the endpoints of the configured connections
    /// (the host's and the tenant's own). Everything else is refused: a ticket cannot make the module fetch an address of the
    /// ticket maker's choosing.
    /// </summary>
    public List<string> AllowedHosts { get; set; } = [];

    /// <summary>Read a server-side copy back and compare its SHA-256 (default), not only its size.</summary>
    public bool VerifyServerSideCopies { get; set; } = true;

    /// <summary>Imports one round of the processor runs at most.</summary>
    public int ImportBatch { get; set; } = 3;

    /// <summary>A running import untouched this long is taken again (its replica died).</summary>
    public TimeSpan ImportStale { get; set; } = TimeSpan.FromMinutes(10);
}
