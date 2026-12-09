namespace soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;

/// <summary>Where a <see cref="MoveJob"/> stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MoveStatus>))]
public enum MoveStatus
{
    /// <summary>The processor copies a few files in every round.</summary>
    Running,
    /// <summary>Stopped by a platform admin; what is copied stays copied. Resume carries on.</summary>
    Paused,
    /// <summary>Every file is where the tenant's placement says.</summary>
    Completed,
    /// <summary>Stopped for good by a platform admin. Files not copied stay where they were; a new job can finish them.</summary>
    Cancelled,
    /// <summary>Several rounds in a row copied nothing (the store is down, a file is missing, the bucket was removed). Resume tries again.</summary>
    Failed
}

/// <summary>
/// A tenant's move of its existing files to where its placement says they belong (each blob to the location of its tier).
/// New files already go there; this job copies the rest, a few at a time, in the background: the old copy keeps serving
/// until a file's copy is verified (size and SHA-256) and switched, so readers never wait. At most one job is active
/// (running, paused or failed) per tenant; the history stays as the audit of what was moved and by whom.
/// </summary>
public sealed class MoveJob : AggregateRoot<Guid>, ITenantOwned
{
    public const int SourceLength = 300;
    public const int ErrorLength = 300;
    public const int UserIdLength = 128;
    /// <summary>How many rounds in a row may copy nothing before the job is <see cref="MoveStatus.Failed"/>.</summary>
    public const int MaxStalledRounds = 3;

    private MoveJob() { } // EF Core

    public string TenantId { get; set; } = "";
    public MoveStatus Status { get; private set; }
    /// <summary>Only files in this location (<c>connection|bucket|prefix</c>, "" for the module's disk) move; null: every file that is elsewhere.</summary>
    public string? Source { get; private set; }
    /// <summary>The old copies are kept (the owner deletes them), instead of deleted once the new copy is verified.</summary>
    public bool KeepOldCopies { get; private set; }
    /// <summary>What was found to move when the job started.</summary>
    public long Total { get; private set; }
    public long TotalBytes { get; private set; }
    public long Moved { get; private set; }
    public long MovedBytes { get; private set; }
    /// <summary>Rounds in a row that copied nothing.</summary>
    public int StalledRounds { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset StartedAt { get; private set; }
    public string StartedBy { get; private set; } = "";
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>Running, paused or failed: the tenant's one job that can still do something.</summary>
    public bool IsActive => Status is MoveStatus.Running or MoveStatus.Paused or MoveStatus.Failed;

    public static MoveJob Start(string? source, bool keepOldCopies, long total, long totalBytes, string by, DateTimeOffset now)
    {
        if (total <= 0) throw new DomainException("There is nothing to move.");
        if (source is { Length: > SourceLength }) throw new DomainException("The source location is too long.");
        return new MoveJob
        {
            Id = Guid.CreateVersion7(now), Status = MoveStatus.Running, Source = source, KeepOldCopies = keepOldCopies,
            Total = total, TotalBytes = totalBytes, StartedAt = now, UpdatedAt = now, StartedBy = By(by)
        };
    }

    public void Pause(DateTimeOffset now)
    {
        if (Status != MoveStatus.Running) throw new DomainException("Only a running move can be paused.");
        Status = MoveStatus.Paused;
        UpdatedAt = now;
    }

    public void Resume(DateTimeOffset now)
    {
        if (Status is not (MoveStatus.Paused or MoveStatus.Failed)) throw new DomainException("Only a paused or failed move can be resumed.");
        Status = MoveStatus.Running;
        StalledRounds = 0;
        LastError = null;
        UpdatedAt = now;
    }

    public void Cancel(DateTimeOffset now)
    {
        if (!IsActive) throw new DomainException("This move has ended.");
        Status = MoveStatus.Cancelled;
        FinishedAt = UpdatedAt = now;
    }

    /// <summary>A round copied <paramref name="files"/> files (<paramref name="bytes"/> bytes).</summary>
    public void Progressed(int files, long bytes, DateTimeOffset now)
    {
        if (Status != MoveStatus.Running) return;
        Moved += files;
        MovedBytes += bytes;
        StalledRounds = 0;
        LastError = null;
        UpdatedAt = now;
    }

    /// <summary>A round copied nothing although there was something to copy.</summary>
    public void Stalled(string error, DateTimeOffset now)
    {
        if (Status != MoveStatus.Running) return;
        StalledRounds++;
        LastError = error.Length > ErrorLength ? error[..ErrorLength] : error;
        UpdatedAt = now;
        if (StalledRounds >= MaxStalledRounds)
        {
            Status = MoveStatus.Failed;
            FinishedAt = null;
        }
    }

    /// <summary>Nothing is left outside the placement.</summary>
    public void Complete(DateTimeOffset now)
    {
        if (Status != MoveStatus.Running) return;
        Status = MoveStatus.Completed;
        LastError = null;
        FinishedAt = UpdatedAt = now;
    }

    private static string By(string by)
    {
        var who = string.IsNullOrWhiteSpace(by) ? "system" : by.Trim();
        return who.Length > UserIdLength ? who[..UserIdLength] : who;
    }
}
