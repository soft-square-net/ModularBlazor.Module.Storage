using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;

/// <summary>What one tier is at one kind of provider: the storage classes that make it, and whether its bytes need a restore first.</summary>
/// <param name="Classes">Storage classes (S3 <c>x-amz-storage-class</c>) a connection can use for this tier; empty: the tier is a placement only (a bucket, a prefix, a server-side tier) and takes no class.</param>
/// <param name="NeedsRestore">The bytes are not readable until a restore request has made a temporary copy.</param>
public sealed record TierOption(StorageTier Tier, IReadOnlyList<string> Classes, bool NeedsRestore, string Note);

/// <summary>
/// The tiers each kind of provider offers. They differ: Amazon S3 has the whole ladder (STANDARD, STANDARD_IA, GLACIER_IR, and the
/// GLACIER / DEEP_ARCHIVE classes that must be restored); MinIO has no archive classes (its Deep tier is a placement, with ILM
/// transitions to a remote tier, read at once); other S3-compatible services have a hot class and, at most, an infrequent-access
/// one. A tier a provider does not offer is hidden by the wizard and refused by the placement checks. This is the module's
/// knowledge of the services, not a live query of them: check your provider's current classes.
/// </summary>
public static class ProviderTiers
{
    private static readonly IReadOnlyList<TierOption> Aws =
    [
        new(StorageTier.Hot, ["STANDARD", "INTELLIGENT_TIERING"], false, "Read at once."),
        new(StorageTier.Cool, ["STANDARD_IA", "ONEZONE_IA"], false, "Read at once; a retrieval fee per GB."),
        new(StorageTier.Archive, ["GLACIER_IR"], false, "Read at once (Glacier Instant Retrieval)."),
        new(StorageTier.Deep, ["GLACIER", "DEEP_ARCHIVE"], true, "Restore first: minutes to 48 hours, then a temporary copy for a few days.")
    ];

    private static readonly IReadOnlyList<TierOption> MinIo =
    [
        new(StorageTier.Hot, ["STANDARD"], false, "Read at once."),
        new(StorageTier.Cool, ["REDUCED_REDUNDANCY"], false, "A bucket or prefix of its own; MinIO has no infrequent-access class (REDUCED_REDUNDANCY only lowers the parity)."),
        new(StorageTier.Archive, [], false, "A bucket or prefix of its own, or a bucket whose ILM rule transitions to a remote tier (read at once)."),
        new(StorageTier.Deep, [], false, "A bucket whose ILM rule transitions to a remote tier; MinIO reads transitioned objects at once, so a restore request is ready as soon as it is looked at.")
    ];

    private static readonly IReadOnlyList<TierOption> Compatible =
    [
        new(StorageTier.Hot, ["STANDARD"], false, "Read at once."),
        new(StorageTier.Cool, ["STANDARD_IA"], false, "Where the service has an infrequent-access class (Cloudflare R2, Wasabi); otherwise a bucket of its own."),
        new(StorageTier.Archive, [], false, "A bucket or prefix of its own."),
        new(StorageTier.Deep, [], false, "A bucket or prefix of its own; the service has no deep class that needs a restore.")
    ];

    private static readonly IReadOnlyList<TierOption> Disk =
    [
        new(StorageTier.Hot, [], false, "A folder on the module's disk."),
        new(StorageTier.Cool, [], false, "Another folder (a slower disk)."),
        new(StorageTier.Archive, [], false, "Another folder."),
        new(StorageTier.Deep, [], false, "Another folder (a slow or offline disk); read at once.")
    ];

    public static IReadOnlyList<TierOption> For(string? provider) => PriceProviders.Normalize(provider) switch
    {
        PriceProviders.AwsS3 => Aws,
        PriceProviders.MinIO => MinIo,
        PriceProviders.Local => Disk,
        _ => Compatible
    };

    public static TierOption? Of(string? provider, StorageTier tier) => For(provider).FirstOrDefault(o => o.Tier == tier);

    /// <summary>Every storage class the provider's tiers can use (what a connection's <c>StorageClass</c> may be).</summary>
    public static IReadOnlyList<string> ClassesOf(string? provider) => [.. For(provider).SelectMany(o => o.Classes).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether objects written with this class must be restored before they are read (S3 GLACIER and DEEP_ARCHIVE).</summary>
    public static bool ClassNeedsRestore(string? storageClass) =>
        (storageClass ?? "").Trim().ToUpperInvariant() is "GLACIER" or "DEEP_ARCHIVE";

    /// <summary>
    /// Why a connection with <paramref name="storageClass"/> cannot serve <paramref name="tier"/> at <paramref name="provider"/>, or null.
    /// A class that needs a restore only serves the Deep tier; Amazon S3 and MinIO refuse a class they do not have (another S3-compatible
    /// service answers for itself, its classes are not known here).
    /// </summary>
    public static string? Problem(string? provider, StorageTier tier, string? storageClass)
    {
        var kind = PriceProviders.Normalize(provider);
        if (Of(kind, tier) is null) return $"{kind} has no {tier} tier.";
        if (string.IsNullOrWhiteSpace(storageClass)) return null;
        var value = storageClass.Trim().ToUpperInvariant();
        if (kind is PriceProviders.AwsS3 or PriceProviders.MinIO && !ClassesOf(kind).Contains(value, StringComparer.Ordinal))
            return $"{kind} has no storage class {value} (it has {string.Join(", ", ClassesOf(kind))}).";
        if (ClassNeedsRestore(value) && tier != StorageTier.Deep) return $"{value} objects must be restored before they are read: use it for the Deep tier only.";
        return null;
    }
}

/// <summary>
/// The prices a tenant sees until it enters its own: <b>placeholders</b>, round numbers in the order of magnitude of public price lists
/// (so a first report is not zero), not quotes of any provider and not current. Every report built on them says so.
/// </summary>
public static class PriceDefaults
{
    public const string Currency = "USD";

    public static IReadOnlyList<(string Provider, StorageTier Tier, decimal Storage, decimal Bulk, decimal Standard, decimal Expedited, decimal Requests)> Rows { get; } =
    [
        (PriceProviders.AwsS3, StorageTier.Hot, 0.023m, 0, 0, 0, 0),
        (PriceProviders.AwsS3, StorageTier.Cool, 0.0125m, 0, 0, 0, 0),
        (PriceProviders.AwsS3, StorageTier.Archive, 0.004m, 0, 0, 0, 0),
        (PriceProviders.AwsS3, StorageTier.Deep, 0.001m, 0.0025m, 0.02m, 0.03m, 0.05m),
        (PriceProviders.MinIO, StorageTier.Hot, 0.01m, 0, 0, 0, 0),
        (PriceProviders.MinIO, StorageTier.Cool, 0.008m, 0, 0, 0, 0),
        (PriceProviders.MinIO, StorageTier.Archive, 0.005m, 0, 0, 0, 0),
        (PriceProviders.MinIO, StorageTier.Deep, 0.003m, 0, 0, 0, 0),
        (PriceProviders.S3Compatible, StorageTier.Hot, 0.015m, 0, 0, 0, 0),
        (PriceProviders.S3Compatible, StorageTier.Cool, 0.01m, 0, 0, 0, 0),
        (PriceProviders.S3Compatible, StorageTier.Archive, 0.006m, 0, 0, 0, 0),
        (PriceProviders.S3Compatible, StorageTier.Deep, 0.004m, 0, 0, 0, 0),
        (PriceProviders.Local, StorageTier.Hot, 0.005m, 0, 0, 0, 0),
        (PriceProviders.Local, StorageTier.Cool, 0.004m, 0, 0, 0, 0),
        (PriceProviders.Local, StorageTier.Archive, 0.003m, 0, 0, 0, 0),
        (PriceProviders.Local, StorageTier.Deep, 0.002m, 0, 0, 0, 0)
    ];
}
