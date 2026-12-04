using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

public class HoldRules
{
    [Fact]
    public void AHoldNamesAModuleAndAReference()
    {
        var hold = Hold.Place(Guid.NewGuid(), null, " Content ", " post:42 ", "  ", false, "svc", Now);
        hold.Owner.ShouldBe("content");
        hold.Reference.ShouldBe("post:42");
        hold.Reason.ShouldBeNull();
        hold.Keeps(1).ShouldBeTrue();
        hold.Keeps(7).ShouldBeTrue();
        hold.IsSame(null, "CONTENT", "post:42").ShouldBeTrue();

        Should.Throw<DomainException>(() => Hold.Place(Guid.NewGuid(), null, "con tent", "post:42", null, false, "svc", Now));
        Should.Throw<DomainException>(() => Hold.Place(Guid.NewGuid(), null, "content", "", null, false, "svc", Now));
        Should.Throw<DomainException>(() => Hold.Place(Guid.NewGuid(), 0, "content", "post:42", null, false, "svc", Now));
    }

    [Fact]
    public void AVersionHoldKeepsOnlyThatVersion()
    {
        var hold = Hold.Place(Guid.NewGuid(), 2, "archiving", "snapshot:1", null, true, "svc", Now);
        hold.Keeps(2).ShouldBeTrue();
        hold.Keeps(3).ShouldBeFalse();
        hold.Legal.ShouldBeTrue();
    }

    [Fact]
    public void ABlobMovesBetweenTiers()
    {
        var blob = Blob.Create("t/acme/2026/12/x", "", 10, Now);
        blob.Tier.ShouldBe(StorageTier.Hot);
        blob.RequestTier(StorageTier.Hot).ShouldBeFalse();
        blob.RequestTier(StorageTier.Archive).ShouldBeTrue();

        blob.MovedTo("cold|bucket|", StorageTier.Archive, Now).ShouldBe("");

        blob.Location.ShouldBe("cold|bucket|");
        blob.TargetTier.ShouldBeNull();
        blob.TierChangedAt.ShouldBe(Now);
    }

    [Fact]
    public void PruningKeepsTheCurrentAndTheRecentlyReplacedVersions()
    {
        var file = File(Root(), "a.txt");
        file.AddVersion(FileVersion.Create("k2", 1, "text/plain", "ana", Now.AddDays(10)), "ana", Now.AddDays(10));
        file.AddVersion(FileVersion.Create("k3", 1, "text/plain", "ana", Now.AddDays(40)), "ana", Now.AddDays(40));

        // Version 1 was replaced on day 10, version 2 on day 40: with 30 days kept, on day 45 only version 1 goes.
        var gone = file.PruneVersions(0, Now.AddDays(15), _ => false, Now.AddDays(45));

        gone.Select(v => v.Number).ShouldBe([1]);
        file.Versions.Select(v => v.Number).Order().ShouldBe([2, 3]);
    }
}
