using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>The office editor's lock: 30 minutes unless refreshed, and the editing session's working version.</summary>
public sealed class WopiLockRules
{
    private static readonly Guid FileId = Guid.NewGuid();

    [Fact]
    public void ALockHoldsForThirtyMinutesUnlessRefreshed()
    {
        var wopiLock = WopiLock.Take(FileId, "L1", "ana", Now);

        wopiLock.IsHeldBy("L1", Now.AddMinutes(29)).ShouldBeTrue();
        wopiLock.IsHeldBy("L2", Now).ShouldBeFalse();
        wopiLock.IsHeldBy("L1", Now.AddMinutes(30)).ShouldBeFalse();

        wopiLock.Refresh(Now.AddMinutes(20));
        wopiLock.IsHeldBy("L1", Now.AddMinutes(49)).ShouldBeTrue();
    }

    [Fact]
    public void AutosavesKeepTheWorkingVersionACheckpointClosesIt()
    {
        var wopiLock = WopiLock.Take(FileId, "L1", "ana", Now);
        wopiLock.Overwrites(1).ShouldBeFalse(); // no save yet: the first makes a new version

        wopiLock.Saved(2, checkpoint: false, Now);
        wopiLock.Overwrites(2).ShouldBeTrue();
        wopiLock.Overwrites(3).ShouldBeFalse(); // someone else's upload made version 3: a new one again

        wopiLock.Saved(2, checkpoint: true, Now);
        wopiLock.Overwrites(2).ShouldBeFalse();
    }

    [Fact]
    public void ANewLockIdIsANewSession()
    {
        var wopiLock = WopiLock.Take(FileId, "L1", "ana", Now);
        wopiLock.Saved(2, checkpoint: false, Now);
        var revision = wopiLock.Revision;

        wopiLock.Replace("L2", "bob", Now.AddMinutes(1));

        wopiLock.Overwrites(2).ShouldBeFalse();
        wopiLock.UserId.ShouldBe("bob");
        wopiLock.Revision.ShouldBeGreaterThan(revision);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void ALockNeedsAnId(string? value) =>
        Should.Throw<DomainException>(() => WopiLock.Take(FileId, value!, "ana", Now));

    [Fact]
    public void ALockIdHasAtMost1024Characters() =>
        Should.Throw<DomainException>(() => WopiLock.Take(FileId, new string('x', 1025), "ana", Now));
}
