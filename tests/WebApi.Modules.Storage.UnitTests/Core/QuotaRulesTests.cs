using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>The quota tree's rules (decisions D14 to D16), without a database.</summary>
public class QuotaRulesTests
{
    private const long MB = 1024 * 1024;

    private static QuotaFigures F(string scope, long? limit, long used = 0, long pending = 0, QuotaMode mode = QuotaMode.Allocated, bool borrow = false) =>
        new(scope, scope, limit, mode, borrow, used, pending);

    private static QuotaLink L(QuotaFigures self, params QuotaFigures[] children) => new(self, children);

    // tenant 100 > photo 60 (sports 40, video 10: 10 left in photo's pool) ; tenant pool: 40
    private static (QuotaFigures Tenant, QuotaFigures Photo, QuotaFigures Sports, QuotaFigures Video) Tree(long photoUsed = 0, long sportsUsed = 0, long videoUsed = 0,
        bool sportsBorrows = false)
    {
        var sports = F("unit:sports", 40 * MB, sportsUsed * MB, borrow: sportsBorrows);
        var video = F("unit:video", 10 * MB, videoUsed * MB);
        var photo = F("unit:photo", 60 * MB, photoUsed * MB);
        var tenant = F("tenant", 100 * MB, (photoUsed) * MB);
        return (tenant, photo, sports, video);
    }

    [Fact]
    public void AWriteInsideEveryLimitFits()
    {
        var t = Tree(photoUsed: 10, sportsUsed: 10);
        var chain = new[] { L(t.Sports), L(t.Photo, t.Sports, t.Video), L(t.Tenant, t.Photo) };
        QuotaRules.Check(chain, 5 * MB).ShouldBeNull();
    }

    [Fact]
    public void ANodeWithNoRoomRefusesAndNamesItself()
    {
        var t = Tree(photoUsed: 40, sportsUsed: 40);
        var chain = new[] { L(t.Sports), L(t.Photo, t.Sports, t.Video), L(t.Tenant, t.Photo) };

        var refusal = QuotaRules.Check(chain, 1 * MB);

        refusal.ShouldNotBeNull();
        refusal.Scope.ShouldBe("unit:sports");
        refusal.Remaining.ShouldBe(0);
        refusal.Limit.ShouldBe(40 * MB);
    }

    [Fact]
    public void UploadsUnderWayCountLikeUse()
    {
        var sports = F("unit:sports", 40 * MB, used: 30 * MB, pending: 8 * MB);
        var refusal = QuotaRules.Check([L(sports)], 3 * MB);
        refusal!.Remaining.ShouldBe(2 * MB);
        QuotaRules.Check([L(sports)], 2 * MB).ShouldBeNull();
    }

    [Fact]
    public void AParentWithNoRoomRefusesAWriteThatFitsItsChild()
    {
        // Sports is within its 40 MB, but the tenant is full: something above is over-allocated or over quota.
        var sports = F("unit:sports", 40 * MB, used: 10 * MB);
        var tenant = F("tenant", 100 * MB, used: 100 * MB);
        QuotaRules.Check([L(sports), L(tenant, sports)], 1 * MB)!.Scope.ShouldBe("tenant");
    }

    [Fact]
    public void ACapNodeIsOnlyACeiling()
    {
        // Two children of 80 under a Cap parent of 100 (overbooked): each may fill its own ceiling while the parent holds.
        var a = F("unit:a", 80 * MB, used: 60 * MB);
        var b = F("unit:b", 80 * MB, used: 20 * MB);
        var parent = F("unit:p", 100 * MB, used: 90 * MB, mode: QuotaMode.Cap);

        QuotaRules.Check([L(a), L(parent, a, b)], 5 * MB).ShouldBeNull();
        QuotaRules.Check([L(a), L(parent, a, b)], 11 * MB)!.Scope.ShouldBe("unit:p");
    }

    [Fact]
    public void AnAllocatedChildKeepsItsShareEvenWhenTheParentsPoolIsFull()
    {
        // photo 60: sports share 40 (used 10), video share 10 (used 10), photo's own files fill the 10 MB pool.
        var sports = F("unit:sports", 40 * MB, used: 10 * MB);
        var video = F("unit:video", 10 * MB, used: 10 * MB);
        var photo = F("unit:photo", 60 * MB, used: 10 * MB + 10 * MB + 10 * MB); // 10 + 10 in children, 10 own
        var tenant = F("tenant", 100 * MB, used: 30 * MB);

        // sports has 30 MB left of its own share: guaranteed
        QuotaRules.Check([L(sports), L(photo, sports, video), L(tenant, photo)], 30 * MB).ShouldBeNull();
        // photo's own files may not take more than the pool
        QuotaRules.Check([L(photo, sports, video), L(tenant, photo)], 1 * MB)!.Scope.ShouldBe("unit:photo");
    }

    [Fact]
    public void AChildThatMayBorrowTakesFromTheParentsPool()
    {
        // sports is full (40 of 40); photo's pool is 10 MB and untouched.
        var sports = F("unit:sports", 40 * MB, used: 40 * MB, borrow: true);
        var video = F("unit:video", 10 * MB);
        var photo = F("unit:photo", 60 * MB, used: 40 * MB);
        var tenant = F("tenant", 100 * MB, used: 40 * MB);
        var chain = new[] { L(sports), L(photo, sports, video), L(tenant, photo) };

        QuotaRules.Check(chain, 10 * MB).ShouldBeNull();                   // the whole pool
        QuotaRules.Check(chain, 11 * MB)!.Scope.ShouldBe("unit:photo");    // not more than the pool
    }

    [Fact]
    public void AChildThatMayNotBorrowStopsAtItsOwnLimit()
    {
        var sports = F("unit:sports", 40 * MB, used: 40 * MB, borrow: false);
        var photo = F("unit:photo", 60 * MB, used: 40 * MB);
        var tenant = F("tenant", 100 * MB, used: 40 * MB);

        QuotaRules.Check([L(sports), L(photo, sports), L(tenant, photo)], 1)!.Scope.ShouldBe("unit:sports");
    }

    [Fact]
    public void ABorrowedByteIsGoneFromWhatOthersMayBorrow()
    {
        // sports (may borrow) already took 6 MB of photo's 10 MB pool (46 of 40); a file in photo itself wants 5 MB.
        var sports = F("unit:sports", 40 * MB, used: 46 * MB, borrow: true);
        var photo = F("unit:photo", 50 * MB, used: 46 * MB);
        var tenant = F("tenant", 100 * MB, used: 46 * MB);

        QuotaRules.Check([L(photo, sports), L(tenant, photo)], 4 * MB).ShouldBeNull();
        QuotaRules.Check([L(photo, sports), L(tenant, photo)], 5 * MB)!.Scope.ShouldBe("unit:photo");
    }

    [Fact]
    public void AnUnlimitedChildOfAnAllocatedParentLivesOnThePool()
    {
        var loose = F("unit:loose", null, used: 8 * MB);
        var photo = F("unit:photo", 10 * MB, used: 8 * MB);
        QuotaRules.Check([L(loose), L(photo, loose)], 2 * MB).ShouldBeNull();
        QuotaRules.Check([L(loose), L(photo, loose)], 3 * MB)!.Scope.ShouldBe("unit:photo");
    }

    [Fact]
    public void NoLimitNowhereMeansNoRefusal() =>
        QuotaRules.Check([L(F("unit:a", null)), L(F("tenant", null))], long.MaxValue / 2).ShouldBeNull();

    [Fact]
    public void LoweringALimitBelowUseBlocksNewWritesButIsAllowed()
    {
        var over = F("unit:a", 5 * MB, used: 8 * MB);
        QuotaRules.Check([L(over)], 1)!.Remaining.ShouldBe(0);
        QuotaRules.CheckDivision(F("tenant", 100 * MB, 90 * MB), 5 * MB, QuotaMode.Allocated, []).ShouldBeNull(); // use is not an allocation
    }

    [Fact]
    public void ChildrenLimitsAddUpToAtMostTheParents()
    {
        var parent = F("unit:photo", 60 * MB);
        var sports = F("unit:sports", 40 * MB);
        var video = F("unit:video", 10 * MB);

        QuotaRules.CheckAllocation(parent, "unit:video", 20 * MB, [sports, video]).ShouldBeNull();           // 40 + 20 = 60
        var problem = QuotaRules.CheckAllocation(parent, "unit:video", 21 * MB, [sports, video]);            // 40 + 21 > 60
        problem.ShouldNotBeNull();
        problem.Allocated.ShouldBe(40 * MB);
        QuotaRules.CheckAllocation(parent, "unit:new", 20 * MB, [sports, video]).ShouldNotBeNull();          // 50 + 20 > 60
    }

    [Fact]
    public void CapParentsAndUnlimitedParentsAllowOverbooking()
    {
        var sports = F("unit:sports", 80 * MB);
        QuotaRules.CheckAllocation(F("unit:p", 100 * MB, mode: QuotaMode.Cap), "unit:video", 80 * MB, [sports]).ShouldBeNull();
        QuotaRules.CheckAllocation(F("unit:p", null), "unit:video", 80 * MB, [sports]).ShouldBeNull();
    }

    [Fact]
    public void AParentCannotShrinkBelowWhatItGaveOutWhileAllocated()
    {
        var children = new[] { F("unit:a", 30 * MB), F("unit:b", 20 * MB) };
        var node = F("unit:p", 60 * MB);
        QuotaRules.CheckDivision(node, 50 * MB, QuotaMode.Allocated, children).ShouldBeNull();
        QuotaRules.CheckDivision(node, 49 * MB, QuotaMode.Allocated, children).ShouldNotBeNull();
        QuotaRules.CheckDivision(node, 10 * MB, QuotaMode.Cap, children).ShouldBeNull(); // Cap may overbook
    }

    [Fact]
    public void AUsersLimitIsTheirOwnElseTheNearestDefaultUpTheTree()
    {
        QuotaRules.UserLimit(200, [20L, 10L]).ShouldBe(200);
        QuotaRules.UserLimit(null, [null, 20L, 10L]).ShouldBe(20);
        QuotaRules.UserLimit(null, [null, null]).ShouldBeNull();
    }

    [Fact]
    public void WarningLevelsFireAtTheChosenPercentages()
    {
        IReadOnlyList<int> levels = [80, 95];
        QuotaRules.Level(79, 100, levels).ShouldBe(0);
        QuotaRules.Level(80, 100, levels).ShouldBe(80);
        QuotaRules.Level(95, 100, levels).ShouldBe(95);
        QuotaRules.Level(100, 100, levels).ShouldBe(95);
        QuotaRules.Level(101, 100, levels).ShouldBe(101);
        QuotaRules.Level(5, null, levels).ShouldBe(0);
    }

    [Fact]
    public void NodesParseTheirWarningLevelsAndRefuseNonsense()
    {
        QuotaNode.NormalizeWarnAt(null).ShouldBe("80,95");
        QuotaNode.NormalizeWarnAt("95, 50 ; 95").ShouldBe("50,95");
        Should.Throw<DomainException>(() => QuotaNode.NormalizeWarnAt("lots"));
        var node = QuotaNode.Create(QuotaKind.Unit, QuotaScopes.Unit(Guid.NewGuid()), "Photo", "/a/b", null, "ana", Now);
        node.ParentScope.ShouldBe("tenant");
        Should.Throw<DomainException>(() => node.SetLimits(-1, QuotaMode.Allocated, false, null, null, "ana", Now));
        node.SetLimits(10, QuotaMode.Cap, true, 5, "90", "ana", Now);
        (node.Limit, node.Mode, node.MayBorrow, node.DefaultUserLimit, node.WarnAt).ShouldBe((10L, QuotaMode.Cap, true, 5L, "90"));
    }

    [Fact]
    public void ScopesRoundTripAUnitId()
    {
        var id = Guid.NewGuid();
        QuotaScopes.UnitIdOf(QuotaScopes.Unit(id)).ShouldBe(id);
        QuotaScopes.UnitIdOf(QuotaScopes.User("ana")).ShouldBeNull();
        QuotaScopes.IsUser(QuotaScopes.User("ana")).ShouldBeTrue();
    }
}
