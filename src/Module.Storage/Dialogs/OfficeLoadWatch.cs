namespace soft.square.net.Module.Storage.Dialogs;

/// <summary>Where the editor in the office window's frame is.</summary>
internal enum OfficeLoad
{
    /// <summary>Not watched: nothing was posted into the frame.</summary>
    Idle,
    Loading,
    /// <summary>Nothing heard for too long. The frame goes on loading: a late answer still counts.</summary>
    Slow,
    /// <summary>The editor itself said it could not load the document.</summary>
    Failed,
    Loaded,
}

/// <summary>
/// The editor's load timeout. A frame says nothing of a server it cannot reach (the API may still answer, from its cached
/// discovery), so the editor's own App_LoadingStatus messages are what tells: its page is up (Frame_Ready), then the
/// document is (Document_Loaded). Each step has its own limit, the second the longer: a large document takes a while.
/// </summary>
internal sealed class OfficeLoadWatch(TimeProvider clock, Action changed) : IDisposable
{
    public static readonly TimeSpan PageLimit = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DocumentLimit = TimeSpan.FromMinutes(2);

    private ITimer? _timer;

    public OfficeLoad State { get; private set; }

    /// <summary>The session was posted into the frame (again, after a retry).</summary>
    public void Start() => Wait(PageLimit);

    public void Stop()
    {
        EndTimer();
        State = OfficeLoad.Idle;
    }

    /// <summary>The status of the editor's App_LoadingStatus message.</summary>
    public void Report(string? status)
    {
        if (State is OfficeLoad.Idle or OfficeLoad.Loaded) return;
        switch (status)
        {
            case "Initialized" or "Frame_Ready" when State != OfficeLoad.Failed:
                Wait(DocumentLimit);
                break;
            case "Document_Loaded":
                EndTimer();
                State = OfficeLoad.Loaded;
                break;
            case "Failed":
                EndTimer();
                State = OfficeLoad.Failed;
                break;
            default:
                return;
        }
        changed();
    }

    private void Wait(TimeSpan limit)
    {
        EndTimer();
        State = OfficeLoad.Loading;
        ITimer? timer = null;
        timer = clock.CreateTimer(_ =>
        {
            // A timer replaced meanwhile may still fire once.
            if (timer != _timer || State != OfficeLoad.Loading) return;
            State = OfficeLoad.Slow;
            changed();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer = timer;
        timer.Change(limit, Timeout.InfiniteTimeSpan);
    }

    private void EndTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => Stop();
}
