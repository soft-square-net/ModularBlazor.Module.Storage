namespace soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;

/// <summary>
/// A rendition that was made and kept in the store, next to its blob (<see cref="Renditions.Key"/>). One file's
/// renditions of one <see cref="Version"/>; when the file gets new bytes or a new focal point, or leaves the tenant,
/// the sweeper finds the old ones (oldest <see cref="CheckedAt"/> first) and deletes them.
/// </summary>
public sealed class Rendition : AggregateRoot<string>, ITenantOwned
{
    public const int KeyLength = 250;

    private Rendition() { } // EF Core

    public string TenantId { get; set; } = "";
    public Guid ItemId { get; private set; }
    public string Version { get; private set; } = "";
    /// <summary>The store it was written to (the blob's; null: the local disk).</summary>
    public string? Location { get; private set; }
    public long Size { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    /// <summary>When the sweeper last found it still in use (its creation at first).</summary>
    public DateTimeOffset CheckedAt { get; private set; }

    public static Rendition Create(string key, Guid itemId, string version, string location, long size, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > KeyLength) throw new DomainException("A rendition needs a key.");
        if (!Renditions.IsVersion(version)) throw new DomainException("A rendition needs a version.");
        return new Rendition
        {
            Id = key, ItemId = itemId, Version = version, Location = location.Length == 0 ? null : location, Size = size,
            CreatedAt = now, CheckedAt = now
        };
    }

    public void Checked(DateTimeOffset now) => CheckedAt = now;
}
