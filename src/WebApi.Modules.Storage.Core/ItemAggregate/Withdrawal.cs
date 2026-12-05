namespace soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;

/// <summary>Why a file (or one version) was withdrawn: each class has its own rules (see <see cref="Withdrawal"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WithdrawalReason>))]
public enum WithdrawalReason
{
    /// <summary>A court order, a complaint, a legal risk: the bytes are kept under a legal hold, as evidence.</summary>
    Legal,
    /// <summary>The licence ended or never covered this use.</summary>
    Rights,
    /// <summary>A bad edit, a wrong crop, a mistake: the newsroom's own decision.</summary>
    Editorial
}

/// <summary>
/// A takedown of a file (<see cref="FileVersion"/> null: every version) or of one version. A withdrawn version is never
/// handed out again (every route answers 410 Gone, uncached), its renditions and thumbnails are deleted, pickers and the
/// office editor refuse it. The bytes are kept: a <see cref="WithdrawalReason.Legal"/> withdrawal also places a legal
/// hold on them (evidence). A withdrawal ends with <see cref="Reinstate"/>; the row stays, as the file's history.
/// <para>A whole-file withdrawal covers the versions the file had when it was withdrawn and, unless it is
/// <see cref="WithdrawalReason.Editorial"/>, every later one too (a legal or rights problem is about the picture, not
/// about one upload of it); after an editorial one, a new version starts clean.</para>
/// </summary>
public sealed class Withdrawal
{
    public const int NoteLength = 1000;

    private Withdrawal() { } // EF Core

    public Guid Id { get; private set; }
    /// <summary>The withdrawn version; null: the whole file.</summary>
    public int? FileVersion { get; private set; }
    public WithdrawalReason Reason { get; private set; }
    /// <summary>Why, in words. For a legal withdrawal only those who may release legal holds read it.</summary>
    public string? Note { get; private set; }
    /// <summary>The file's newest version when it was withdrawn (an editorial whole-file withdrawal covers up to it).</summary>
    public int ThroughVersion { get; private set; }
    public string By { get; private set; } = "";
    public DateTimeOffset At { get; private set; }
    public DateTimeOffset? ReinstatedAt { get; private set; }
    public string? ReinstatedBy { get; private set; }

    public bool IsActive => ReinstatedAt is null;

    internal static Withdrawal Create(int? fileVersion, WithdrawalReason reason, string? note, int throughVersion, string by, DateTimeOffset now)
    {
        if (!Enum.IsDefined(reason)) throw new DomainException("A withdrawal's reason is legal, rights or editorial.");
        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (text is { Length: > NoteLength }) throw new DomainException($"A withdrawal's note is at most {NoteLength} characters.");
        return new Withdrawal
        {
            Id = Guid.CreateVersion7(now),
            FileVersion = fileVersion,
            Reason = reason,
            Note = text,
            ThroughVersion = throughVersion,
            By = string.IsNullOrWhiteSpace(by) ? "system" : by,
            At = now
        };
    }

    /// <summary>Whether this withdrawal, while active, covers version <paramref name="number"/>.</summary>
    public bool Covers(int number) =>
        IsActive && (FileVersion is { } version
            ? version == number
            : Reason != WithdrawalReason.Editorial || number <= ThroughVersion);

    internal void Reinstate(string by, DateTimeOffset now)
    {
        if (!IsActive) throw new DomainException("This withdrawal has already ended.");
        ReinstatedAt = now;
        ReinstatedBy = string.IsNullOrWhiteSpace(by) ? "system" : by;
    }

    /// <summary>The hold reference of a legal withdrawal's evidence hold (owner <c>storage</c>).</summary>
    public string HoldReference => $"withdrawal:{Id:N}";
}
