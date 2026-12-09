using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

public sealed class MoveJobRules
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private static MoveJob Job() => MoveJob.Start(null, false, 10, 1000, "root", Now);

    [Fact]
    public void AMoveStartsRunningWithWhatWasFound()
    {
        var job = MoveJob.Start("minio|old|", keepOldCopies: true, 10, 1000, "root", Now);

        job.Status.ShouldBe(MoveStatus.Running);
        job.IsActive.ShouldBeTrue();
        (job.Total, job.TotalBytes, job.Moved).ShouldBe((10, 1000, 0));
        job.Source.ShouldBe("minio|old|");
        job.KeepOldCopies.ShouldBeTrue();
        job.StartedBy.ShouldBe("root");
        job.FinishedAt.ShouldBeNull();
    }

    [Fact]
    public void ThereMustBeSomethingToMove() =>
        Should.Throw<DomainException>(() => MoveJob.Start(null, false, 0, 0, "root", Now));

    [Fact]
    public void ProgressAddsUpAndClearsTheStall()
    {
        var job = Job();
        job.Stalled("down", Now);

        job.Progressed(3, 300, Now.AddMinutes(1));

        (job.Moved, job.MovedBytes, job.StalledRounds, job.LastError).ShouldBe((3, 300, 0, null));
        job.UpdatedAt.ShouldBe(Now.AddMinutes(1));
    }

    [Fact]
    public void ThreeRoundsWithoutProgressFailTheMoveAndResumeTriesAgain()
    {
        var job = Job();
        job.Stalled("a", Now);
        job.Stalled("b", Now);
        job.Status.ShouldBe(MoveStatus.Running);

        job.Stalled("c", Now);

        job.Status.ShouldBe(MoveStatus.Failed);
        job.LastError.ShouldBe("c");
        job.IsActive.ShouldBeTrue(); // still the tenant's move: resume or cancel it

        job.Resume(Now.AddMinutes(5));
        (job.Status, job.StalledRounds, job.LastError).ShouldBe((MoveStatus.Running, 0, null));
    }

    [Fact]
    public void ALongErrorIsCut()
    {
        var job = Job();
        job.Stalled(new string('x', 1000), Now);
        job.LastError!.Length.ShouldBe(MoveJob.ErrorLength);
    }

    [Fact]
    public void PauseAndResumeOnlyWhereTheyMakeSense()
    {
        var job = Job();
        Should.Throw<DomainException>(() => job.Resume(Now)); // running already

        job.Pause(Now);
        job.Status.ShouldBe(MoveStatus.Paused);
        Should.Throw<DomainException>(() => job.Pause(Now));

        job.Progressed(5, 500, Now); // a round that was in flight when it was paused changes nothing
        job.Moved.ShouldBe(0);

        job.Resume(Now);
        job.Status.ShouldBe(MoveStatus.Running);
    }

    [Fact]
    public void CancellingEndsItForGood()
    {
        var job = Job();
        job.Pause(Now);

        job.Cancel(Now.AddMinutes(2));

        job.Status.ShouldBe(MoveStatus.Cancelled);
        job.IsActive.ShouldBeFalse();
        job.FinishedAt.ShouldBe(Now.AddMinutes(2));
        Should.Throw<DomainException>(() => job.Cancel(Now));
        Should.Throw<DomainException>(() => job.Resume(Now));
    }

    [Fact]
    public void ACompleteMoveIsFinished()
    {
        var job = Job();
        job.Progressed(10, 1000, Now);

        job.Complete(Now.AddMinutes(3));

        job.Status.ShouldBe(MoveStatus.Completed);
        job.IsActive.ShouldBeFalse();
        job.FinishedAt.ShouldBe(Now.AddMinutes(3));
    }

    [Fact]
    public void APausedMoveIsNotCompletedByARoundThatWasInFlight()
    {
        var job = Job();
        job.Pause(Now);
        job.Complete(Now);
        job.Status.ShouldBe(MoveStatus.Paused);
    }
}
