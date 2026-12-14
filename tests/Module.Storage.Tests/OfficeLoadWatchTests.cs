using soft.square.net.Module.Storage.Dialogs;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>The office window's load timeout: what the editor reports, against a clock moved by hand.</summary>
public sealed class OfficeLoadWatchTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly Clock _clock = new();
    private int _changes;

    private OfficeLoadWatch Started()
    {
        var watch = new OfficeLoadWatch(_clock, () => _changes++);
        watch.Start();
        return watch;
    }

    [Fact]
    public void An_editor_that_never_answers_is_slow_after_the_page_limit()
    {
        var watch = Started();

        _clock.Advance(OfficeLoadWatch.PageLimit - Second);
        watch.State.ShouldBe(OfficeLoad.Loading);
        _changes.ShouldBe(0);

        _clock.Advance(Second);
        watch.State.ShouldBe(OfficeLoad.Slow);
        _changes.ShouldBe(1);
    }

    [Fact]
    public void A_late_answer_after_the_message_still_opens_the_document()
    {
        var watch = Started();
        _clock.Advance(OfficeLoadWatch.PageLimit);

        watch.Report("Frame_Ready");
        watch.State.ShouldBe(OfficeLoad.Loading);

        watch.Report("Document_Loaded");
        watch.State.ShouldBe(OfficeLoad.Loaded);
        _clock.Advance(TimeSpan.FromHours(1));
        watch.State.ShouldBe(OfficeLoad.Loaded);
    }

    [Fact]
    public void Once_the_editors_page_is_up_the_document_has_the_longer_limit()
    {
        var watch = Started();
        watch.Report("Initialized");
        watch.Report("Frame_Ready");

        _clock.Advance(OfficeLoadWatch.DocumentLimit - Second);
        watch.State.ShouldBe(OfficeLoad.Loading);
        _clock.Advance(Second);
        watch.State.ShouldBe(OfficeLoad.Slow);
    }

    [Fact]
    public void The_editors_failure_is_shown_at_once()
    {
        var watch = Started();
        watch.Report("Frame_Ready");

        watch.Report("Failed");

        watch.State.ShouldBe(OfficeLoad.Failed);
        watch.Report("Frame_Ready");
        watch.State.ShouldBe(OfficeLoad.Failed);
    }

    [Fact]
    public void A_retry_starts_the_wait_again_and_a_closed_window_stops_it()
    {
        var watch = Started();
        _clock.Advance(OfficeLoadWatch.PageLimit);
        watch.Stop();
        watch.Start();
        watch.State.ShouldBe(OfficeLoad.Loading);

        watch.Dispose();
        _clock.Advance(OfficeLoadWatch.PageLimit);
        watch.State.ShouldBe(OfficeLoad.Idle);
        watch.Report("Document_Loaded");
        watch.State.ShouldBe(OfficeLoad.Idle);
    }

    private sealed class Clock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private TimeSpan _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state));
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
            {
                timer.Due = null;
                timer.Fire();
            }
        }

        private sealed class Timer(Clock clock, Action fire) : ITimer
        {
            public TimeSpan? Due { get; set; }
            public Action Fire { get; } = fire;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
                return true;
            }

            public void Dispose() => Due = null;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
