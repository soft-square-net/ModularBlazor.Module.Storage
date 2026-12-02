namespace soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;

/// <summary>
/// A WOPI lock on a file (one row per file, keyed by the file's id): the office editor holds it while a document is
/// open for editing, so nothing else writes the file meanwhile. Locks expire after <see cref="Lifetime"/> unless the
/// editor refreshes them. The lock is also the editing session's memory of what it saved: the version its first save
/// made (<see cref="WorkingVersion"/>), which later autosaves overwrite until a deliberate save (a checkpoint) closes it,
/// so the history gets one version per save the user asked for, not one per autosave.
/// </summary>
public sealed class WopiLock : AggregateRoot<Guid>, ITenantOwned
{
    /// <summary>WOPI: a lock lasts 30 minutes unless refreshed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    /// <summary>WOPI: lock ids are at most 1024 characters.</summary>
    public const int LockLength = 1024;

    private WopiLock() { } // EF Core

    public string TenantId { get; set; } = "";
    /// <summary>The engine's lock id (opaque; the same for everyone editing the document together).</summary>
    public string Value { get; private set; } = "";
    /// <summary>Who took it (the token's user).</summary>
    public string UserId { get; private set; } = "";
    public DateTimeOffset LockedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    /// <summary>The version this lock's saves write into, while it is not checkpointed; null before the first save.</summary>
    public int? WorkingVersion { get; private set; }
    /// <summary>Concurrency token: two saves of the same lock never both decide where to write.</summary>
    public int Revision { get; private set; }

    public static WopiLock Take(Guid itemId, string value, string userId, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(value) || value.Length > LockLength) throw new DomainException("A lock needs an id of at most 1024 characters.");
        if (string.IsNullOrWhiteSpace(userId)) throw new DomainException("A lock needs a user.");
        return new WopiLock { Id = itemId, Value = value, UserId = userId, LockedAt = now, ExpiresAt = now + Lifetime };
    }

    public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now;

    /// <summary>Whether <paramref name="value"/> is this lock and it still holds.</summary>
    public bool IsHeldBy(string? value, DateTimeOffset now) => !IsExpired(now) && string.Equals(Value, value, StringComparison.Ordinal);

    public void Refresh(DateTimeOffset now)
    {
        ExpiresAt = now + Lifetime;
        Revision++;
    }

    /// <summary>UnlockAndRelock, or a new lock over an expired one: a new id, a new editing session (no working version).</summary>
    public void Replace(string value, string userId, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(value) || value.Length > LockLength) throw new DomainException("A lock needs an id of at most 1024 characters.");
        Value = value;
        UserId = userId;
        LockedAt = now;
        ExpiresAt = now + Lifetime;
        WorkingVersion = null;
        Revision++;
    }

    /// <summary>
    /// Where a save goes: true when it overwrites <see cref="WorkingVersion"/> (still the file's current version), false
    /// when it makes a new version.
    /// </summary>
    public bool Overwrites(int currentVersion) => WorkingVersion == currentVersion;

    /// <summary>
    /// After a save into <paramref name="version"/>: an autosave keeps it open for the next saves; a deliberate save
    /// (<paramref name="checkpoint"/>) closes it, so the next save starts a new version.
    /// </summary>
    public void Saved(int version, bool checkpoint, DateTimeOffset now)
    {
        WorkingVersion = checkpoint ? null : version;
        ExpiresAt = now + Lifetime; // a save shows the editor is alive
        Revision++;
    }
}
