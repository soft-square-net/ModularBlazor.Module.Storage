namespace soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;

/// <summary>
/// One row of the tenant's editable price table: what a provider charges for a tier, per GB (2^30 bytes) and month, and for
/// restoring from it. The numbers are the tenant's own to enter from its contract or invoice; the module ships only clearly marked
/// placeholders (<see cref="PriceDefaults"/>), never quotes. Costs in the report are estimates from these.
/// </summary>
public sealed class PriceEntry : AggregateRoot<Guid>, ITenantOwned
{
    public const int ProviderLength = 20;
    public const int CurrencyLength = 3;
    public const int NoteLength = 200;

    private PriceEntry() { } // EF Core

    public string TenantId { get; set; } = "";
    /// <summary><see cref="PriceProviders"/>: AwsS3, MinIO, S3Compatible or Local.</summary>
    public string Provider { get; private set; } = "";
    public Core.BlobAggregate.StorageTier Tier { get; private set; }
    /// <summary>ISO 4217 (USD, EUR, EGP, ...); every row of a tenant's table has the same one.</summary>
    public string Currency { get; private set; } = "USD";
    public decimal StoragePerGbMonth { get; private set; }
    /// <summary>Per GB restored, by speed (only the Deep tier of a provider with restores uses them).</summary>
    public decimal RestoreBulkPerGb { get; private set; }
    public decimal RestoreStandardPerGb { get; private set; }
    public decimal RestoreExpeditedPerGb { get; private set; }
    /// <summary>Per 1000 restore requests.</summary>
    public decimal RestoreRequestsPer1000 { get; private set; }
    public string? Note { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public string UpdatedBy { get; private set; } = "";

    public static PriceEntry Create(string provider, Core.BlobAggregate.StorageTier tier, string currency, decimal storage, decimal bulk, decimal standard,
        decimal expedited, decimal requests, string? note, string by, DateTimeOffset now)
    {
        var entry = new PriceEntry { Id = Guid.CreateVersion7(now) };
        entry.Set(provider, tier, currency, storage, bulk, standard, expedited, requests, note, by, now);
        return entry;
    }

    public void Set(string provider, Core.BlobAggregate.StorageTier tier, string currency, decimal storage, decimal bulk, decimal standard,
        decimal expedited, decimal requests, string? note, string by, DateTimeOffset now)
    {
        if (!PriceProviders.IsKnown(provider)) throw new DomainException($"Unknown provider '{provider}'.");
        var code = (currency ?? "").Trim().ToUpperInvariant();
        if (code.Length != CurrencyLength || !code.All(char.IsAsciiLetter)) throw new DomainException("The currency is a three-letter code (USD, EUR, ...).");
        foreach (var price in new[] { storage, bulk, standard, expedited, requests })
            if (price is < 0 or > 1_000_000m) throw new DomainException("A price is between 0 and 1,000,000.");
        Provider = PriceProviders.Normalize(provider);
        Tier = tier;
        Currency = code;
        StoragePerGbMonth = storage;
        RestoreBulkPerGb = bulk;
        RestoreStandardPerGb = standard;
        RestoreExpeditedPerGb = expedited;
        RestoreRequestsPer1000 = requests;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim() is { } n && n.Length > NoteLength ? n[..NoteLength] : note.Trim();
        UpdatedAt = now;
        UpdatedBy = by.Length > 128 ? by[..128] : by;
    }

    public decimal RestorePerGb(RestoreAggregate.RestoreSpeed speed) => speed switch
    {
        RestoreAggregate.RestoreSpeed.Bulk => RestoreBulkPerGb,
        RestoreAggregate.RestoreSpeed.Expedited => RestoreExpeditedPerGb,
        _ => RestoreStandardPerGb
    };
}

/// <summary>The provider kinds a price (and a tier list) is kept for.</summary>
public static class PriceProviders
{
    public const string AwsS3 = "AwsS3";
    public const string MinIO = "MinIO";
    public const string S3Compatible = "S3Compatible";
    public const string Local = "Local";

    public static readonly IReadOnlyList<string> All = [AwsS3, MinIO, S3Compatible, Local];

    public static bool IsKnown(string? provider) => All.Contains(Normalize(provider), StringComparer.Ordinal);

    public static string Normalize(string? provider) =>
        All.FirstOrDefault(p => p.Equals((provider ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ?? (provider ?? "").Trim();
}

/// <summary>
/// One day's picture of what a scope keeps in a tier at a provider: the logical bytes of every file version (D16: the recycle bin
/// included until purged, every version counted) and how many versions. The cost report averages these over a month. Taken by the
/// snapshot job once a day from the items (the same attribution as the usage counters), per tenant total, unit and collection.
/// </summary>
public sealed class UsageSnapshot : ITenantOwned
{
    public const int ScopeIdLength = 64;

    private UsageSnapshot() { } // EF Core

    public Guid Id { get; private set; }
    public string TenantId { get; set; } = "";
    /// <summary>The UTC day as yyyyMMdd (a plain number: every database engine stores it the same way).</summary>
    public int Day { get; private set; }
    public SnapshotScope ScopeKind { get; private set; }
    /// <summary>"tenant", a unit's id (N format) or a collection folder's id (N format).</summary>
    public string ScopeId { get; private set; } = "";
    public Core.BlobAggregate.StorageTier Tier { get; private set; }
    public string Provider { get; private set; } = "";
    public long Bytes { get; private set; }
    public long Objects { get; private set; }

    public static UsageSnapshot Create(int day, SnapshotScope kind, string scopeId, Core.BlobAggregate.StorageTier tier, string provider, long bytes, long objects, DateTimeOffset now) =>
        new() { Id = Guid.CreateVersion7(now), Day = day, ScopeKind = kind, ScopeId = scopeId, Tier = tier, Provider = provider, Bytes = bytes, Objects = objects };

    public static int DayOf(DateTimeOffset at) => at.UtcDateTime.Year * 10000 + at.UtcDateTime.Month * 100 + at.UtcDateTime.Day;
}

[JsonConverter(typeof(JsonStringEnumConverter<SnapshotScope>))]
public enum SnapshotScope
{
    Tenant,
    Unit,
    Collection
}
