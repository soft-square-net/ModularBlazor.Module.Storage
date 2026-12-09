using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;

/// <summary>Whether a blob has a thumbnail (images only), stored next to it under <see cref="Blob.ThumbnailKey"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ThumbnailState>))]
public enum ThumbnailState
{
    /// <summary>Not an image the module can read, or written before thumbnails existed.</summary>
    None,
    /// <summary>Waiting for the processor (after the scan, when there is one).</summary>
    Pending,
    Ready,
    /// <summary>The image could not be read; not tried again.</summary>
    Failed
}

/// <summary>
/// How fast and how dear a blob's bytes are: each tier is a placement of its own (a connection, a bucket, a prefix), so
/// a tenant can keep old files in a cheaper bucket or storage class. Hot, Cool and Archive are read at once; <see cref="Deep"/> may
/// have to be restored first (S3 GLACIER / DEEP_ARCHIVE): see <c>RestoreRequest</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<StorageTier>))]
public enum StorageTier
{
    /// <summary>The tenant's placement: where every new blob is written.</summary>
    Hot,
    /// <summary>Kept, read now and then (S3 STANDARD_IA, a MinIO tier).</summary>
    Cool,
    /// <summary>Kept for the record, rarely read (S3 GLACIER_IR); still read at once.</summary>
    Archive,
    /// <summary>
    /// Kept for the record, almost never read (S3 GLACIER or DEEP_ARCHIVE). On a provider whose deep class needs a restore, the bytes
    /// are not readable until a restore request has made a temporary copy available for a few days; on one without such a class
    /// (a MinIO tier, a plain cheap bucket) they are read at once and a restore request is ready as soon as it is looked at.
    /// </summary>
    Deep
}

/// <summary>
/// Bytes in the storage provider, by an immutable key (<c>t/{tenant}/{yyyy}/{MM}/{id}</c>). Copies of a file and its
/// versions share blobs, so a blob counts the versions that use it; the garbage collector removes the ones nobody
/// uses after the recycle bin is emptied. What is known about the bytes lives here too, once for every copy: the virus
/// scan's verdict and the thumbnail.
/// </summary>
public sealed class Blob : AggregateRoot<string>, ITenantOwned
{
    private Blob() { } // EF Core

    public const int LocationLength = 300;
    public const int ThreatLength = 200;
    public const int Sha256Length = 64;
    public const int FixityErrorLength = 300;

    public string TenantId { get; set; } = "";
    /// <summary>The store the bytes were written to (<c>connection|bucket|prefix</c>; null: the local disk).</summary>
    public string? Location { get; private set; }
    public long Size { get; private set; }
    public int References { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The virus scan: <see cref="ScanStatus.Pending"/> until the scanner has read the bytes (Clean without a scanner).</summary>
    public ScanStatus Scan { get; private set; }
    /// <summary>What the scanner found, when <see cref="Scan"/> is <see cref="ScanStatus.Infected"/>.</summary>
    public string? Threat { get; private set; }
    public DateTimeOffset? ScannedAt { get; private set; }
    public ThumbnailState Thumbnail { get; private set; }
    /// <summary>Images: the size of the upright picture (after the EXIF orientation), measured for renditions; null until then.</summary>
    public int? Width { get; private set; }
    public int? Height { get; private set; }

    /// <summary>
    /// The SHA-256 of the bytes (64 hex digits), taken when they were written (an upload, an import, a move's copy) or, for blobs
    /// older than that or too big to read back at once, by the fixity job's first pass; null until then.
    /// </summary>
    public string? Sha256 { get; private set; }
    public DateTimeOffset? HashedAt { get; private set; }
    /// <summary>The last time the fixity job read the bytes back and compared them to <see cref="Sha256"/> and <see cref="Size"/>.</summary>
    public DateTimeOffset? FixityCheckedAt { get; private set; }
    /// <summary>What the last fixity check found wrong (the bytes changed, shrank or are missing); null when it passed or never ran.</summary>
    public string? FixityError { get; private set; }
    /// <summary>
    /// The per-folder placement (<c>FolderPlacement</c>) these bytes were written under, when a folder with a placement of its own
    /// (an archive collection) decided where they go. Such blobs stay out of the tenant's move to its own placement, and their tiers
    /// are the folder placement's.
    /// </summary>
    public Guid? PlacementId { get; private set; }

    /// <summary>The tier the bytes are in (where <see cref="Location"/> points).</summary>
    public StorageTier Tier { get; private set; }
    /// <summary>
    /// The bytes are in an archive storage class (S3 GLACIER / DEEP_ARCHIVE) and cannot be read until a restore request has made a
    /// temporary copy (<c>RestoreRequest</c>). Set when the mover puts them in such a place, cleared when they leave it. The thumbnail
    /// stays readable (see S3BlobStore).
    /// </summary>
    public bool RestoreRequired { get; private set; }
    /// <summary>A move asked for and not done yet: the mover copies the bytes there, then forgets the old copy.</summary>
    public StorageTier? TargetTier { get; private set; }
    public DateTimeOffset? TierChangedAt { get; private set; }
    /// <summary>Concurrency token of the mover: a move and a purge never both decide where the bytes are.</summary>
    public int Moves { get; private set; }

    /// <summary>Asks for the bytes to be moved to <paramref name="tier"/>; asking for the tier they are in cancels a move.</summary>
    /// <returns>Whether something is (still) to be done.</returns>
    public bool RequestTier(StorageTier tier)
    {
        TargetTier = tier == Tier ? null : tier;
        return TargetTier is not null;
    }

    /// <summary>The mover copied the bytes (and the thumbnail) to <paramref name="location"/>; the old copy can go.</summary>
    /// <returns>Where the bytes were before.</returns>
    public string MovedTo(string location, StorageTier tier, DateTimeOffset now, bool restoreRequired = false)
    {
        if (location.Length > LocationLength) throw new DomainException("The storage location is too long.");
        var old = Location ?? "";
        Location = location.Length == 0 ? null : location;
        Tier = tier;
        RestoreRequired = restoreRequired;
        TargetTier = TargetTier == tier ? null : TargetTier;
        TierChangedAt = now;
        Moves++;
        return old;
    }

    /// <summary>Where the thumbnail is (same store), when <see cref="Thumbnail"/> is <see cref="ThumbnailState.Ready"/>.</summary>
    public string ThumbnailKey => Id + ".thumb.webp";

    /// <param name="scan">A scanner is configured: the bytes wait for it.</param>
    /// <param name="thumbnail">The bytes are an image to make a thumbnail of.</param>
    /// <param name="sha256">The checksum, when the writer has it (hex).</param>
    /// <param name="placementId">The folder placement the bytes were written under (see <see cref="PlacementId"/>).</param>
    public static Blob Create(string key, string location, long size, DateTimeOffset now, bool scan = false, bool thumbnail = false,
        string? sha256 = null, Guid? placementId = null)
    {
        var blob = new Blob
        {
            Id = key, Location = location.Length == 0 ? null : location, Size = size, References = 1, CreatedAt = now,
            Scan = scan ? ScanStatus.Pending : ScanStatus.Clean,
            Thumbnail = thumbnail ? ThumbnailState.Pending : ThumbnailState.None,
            PlacementId = placementId
        };
        if (sha256 is not null) blob.Hashed(sha256, now);
        return blob;
    }

    /// <summary>The checksum of the bytes, as read at <paramref name="now"/>. Once known it is never replaced (a different value is a fixity failure, not a new truth).</summary>
    public void Hashed(string sha256, DateTimeOffset now)
    {
        var hash = NormalizeHash(sha256);
        if (Sha256 is not null)
        {
            if (!Sha256.Equals(hash, StringComparison.Ordinal)) throw new DomainException("The bytes have a checksum already, and it is a different one.");
            return;
        }
        Sha256 = hash;
        HashedAt = now;
    }

    /// <summary>The fixity check read the bytes back and they match.</summary>
    public void FixityPassed(DateTimeOffset now)
    {
        FixityCheckedAt = now;
        FixityError = null;
    }

    /// <summary>The fixity check found the bytes wrong (or missing). They are kept as they are for the owner to decide.</summary>
    public void FixityFailed(string error, DateTimeOffset now)
    {
        FixityCheckedAt = now;
        FixityError = error.Length > FixityErrorLength ? error[..FixityErrorLength] : error;
    }

    /// <summary>Whether the last fixity check failed.</summary>
    public bool FixityBroken => FixityError is not null;

    /// <summary>A hex SHA-256 in upper case, or a <see cref="DomainException"/>.</summary>
    public static string NormalizeHash(string sha256)
    {
        var hash = (sha256 ?? "").Trim().ToUpperInvariant();
        if (hash.Length != Sha256Length || !hash.All(Uri.IsHexDigit)) throw new DomainException("A SHA-256 is 64 hex digits.");
        return hash;
    }

    public void AddReference() => References++;

    public void Release() => References = Math.Max(0, References - 1);

    /// <summary>The scanner's verdict. An infected blob gets no thumbnail.</summary>
    public void Scanned(string? threat, DateTimeOffset now)
    {
        Scan = threat is null ? ScanStatus.Clean : ScanStatus.Infected;
        Threat = threat is { Length: > ThreatLength } ? threat[..ThreatLength] : threat;
        ScannedAt = now;
        if (Scan == ScanStatus.Infected && Thumbnail == ThumbnailState.Pending) Thumbnail = ThumbnailState.None;
    }

    /// <summary>The upright picture's size, once read from the bytes.</summary>
    public void Measured(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new DomainException("An image has a size.");
        Width = width;
        Height = height;
    }

    public void ThumbnailMade(bool made) => Thumbnail = made ? ThumbnailState.Ready : ThumbnailState.Failed;

    /// <summary>The thumbnail was deleted (its file was withdrawn): none until it is asked for again.</summary>
    public void ThumbnailDropped()
    {
        if (Thumbnail == ThumbnailState.Ready) Thumbnail = ThumbnailState.None;
    }

    /// <summary>Asks the processor for a thumbnail again (a withdrawn file reinstated); returns whether it will make one.</summary>
    public bool ThumbnailWanted()
    {
        if (Thumbnail != ThumbnailState.None || Scan == ScanStatus.Infected) return false;
        Thumbnail = ThumbnailState.Pending;
        return true;
    }

    /// <summary>A new key for a tenant's blob; never derived from a file name.</summary>
    public static string NewKey(string tenantId, DateTimeOffset now) =>
        $"t/{tenantId}/{now.UtcDateTime:yyyy}/{now.UtcDateTime:MM}/{Guid.CreateVersion7(now):N}";
}
