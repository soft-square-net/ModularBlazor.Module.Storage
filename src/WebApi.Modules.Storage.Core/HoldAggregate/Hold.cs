namespace soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;

/// <summary>
/// A hold keeps a file (or one of its versions) from going away: while it has one, the file cannot be deleted, moved to
/// the recycle bin or purged, and a held version is neither deleted nor pruned by the version retention. Storage knows
/// nothing of what holds it: the <see cref="Owner"/> (a module id: <c>content</c>, <c>archiving</c>) and its
/// <see cref="Reference"/> (<c>post:42</c>, <c>snapshot:7</c>, <c>legal:case-12</c>) are opaque, and the owner releases
/// its holds when it no longer needs them. A file can have many holds; one per owner, reference and version.
/// </summary>
public sealed class Hold : AggregateRoot<Guid>, ITenantOwned
{
    public const int OwnerLength = 64;
    public const int ReferenceLength = 200;
    public const int ReasonLength = 500;

    private Hold() { } // EF Core

    public string TenantId { get; set; } = "";
    public Guid ItemId { get; private set; }
    /// <summary>The held version; null holds the whole file (every version, and the file itself).</summary>
    public int? FileVersion { get; private set; }
    public string Owner { get; private set; } = "";
    public string Reference { get; private set; } = "";
    public string? Reason { get; private set; }
    /// <summary>A legal hold: shown as such, and released only by whoever may release legal holds.</summary>
    public bool Legal { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string CreatedBy { get; private set; } = "";

    public static Hold Place(Guid itemId, int? fileVersion, string owner, string reference, string? reason, bool legal, string by, DateTimeOffset now)
    {
        if (itemId == Guid.Empty) throw new DomainException("A hold needs a file.");
        if (fileVersion is < 1) throw new DomainException("A version number starts at 1.");
        var text = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (text is { Length: > ReasonLength }) throw new DomainException($"A reason is at most {ReasonLength} characters.");
        return new Hold
        {
            Id = Guid.CreateVersion7(now),
            ItemId = itemId,
            FileVersion = fileVersion,
            Owner = NormalizeOwner(owner),
            Reference = NormalizeReference(reference),
            Reason = text,
            Legal = legal,
            CreatedAt = now,
            CreatedBy = string.IsNullOrWhiteSpace(by) ? "system" : by
        };
    }

    /// <summary>Whether this hold keeps version <paramref name="number"/> (a whole-file hold keeps them all).</summary>
    public bool Keeps(int number) => FileVersion is null || FileVersion == number;

    /// <summary>The same owner, reference and version: placing it again changes nothing.</summary>
    public bool IsSame(int? fileVersion, string owner, string reference) =>
        FileVersion == fileVersion && Owner == NormalizeOwner(owner) && Reference == NormalizeReference(reference);

    /// <summary>A module id: lower case letters, digits, dots and hyphens.</summary>
    public static string NormalizeOwner(string? owner)
    {
        var value = (owner ?? "").Trim().ToLowerInvariant();
        if (value.Length is 0 or > OwnerLength || !value.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-'))
            throw new DomainException($"A hold's owner is a module id (letters, digits, '.' and '-', at most {OwnerLength} characters).");
        return value;
    }

    public static string NormalizeReference(string? reference)
    {
        var value = (reference ?? "").Trim();
        if (value.Length is 0 or > ReferenceLength || value.Any(char.IsControl))
            throw new DomainException($"A hold's reference is some text of at most {ReferenceLength} characters.");
        return value;
    }
}
