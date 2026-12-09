using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>The cost maths and the restore request rules (A10). Prices here are test numbers, not quotes.</summary>
public class DeepTierAndCostRules
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static PriceRow? Prices(string provider, StorageTier tier) => (provider, tier) switch
    {
        ("AwsS3", StorageTier.Hot) => new PriceRow(0.30m),
        ("AwsS3", StorageTier.Deep) => new PriceRow(0.03m, 0.01m, 0.10m, 0.50m, 5m),
        _ => null
    };

    private static DayUsage U(int day, string scope, StorageTier tier, long gb, string provider = "AwsS3") => new(day, scope, tier, provider, gb * Gb);

    [Fact]
    public void AFullMonthOfOneGbCostsTheMonthlyPrice()
    {
        // November has 30 days; one snapshot on day 1 is carried forward.
        var result = CostCalculator.Compute(2026, 11, [U(20261101, "u1", StorageTier.Hot, 1)], [], Prices);
        result.DaysCovered.ShouldBe(30);
        result.Lines.Single().Storage.ShouldBe(0.30m);
        result.Total.ShouldBe(0.30m);
        result.Unpriced.ShouldBeEmpty();
    }

    [Fact]
    public void AFileKeptForHalfAMonthCostsHalf()
    {
        // First snapshot on day 16: 15 of 30 days.
        var result = CostCalculator.Compute(2026, 11, [U(20261116, "u1", StorageTier.Hot, 2)], [], Prices);
        result.DaysCovered.ShouldBe(15);
        result.Lines.Single().Tiers.Single().AverageGb.ShouldBe(1m);
        result.Total.ShouldBe(0.30m);
    }

    [Fact]
    public void ALaterSnapshotReplacesTheEarlierOneFromItsDay()
    {
        // 1 GB for days 1-10, then 4 GB for days 11-30: (10*1 + 20*4)/30 = 3 GB-months.
        var result = CostCalculator.Compute(2026, 11, [U(20261101, "u1", StorageTier.Hot, 1), U(20261111, "u1", StorageTier.Hot, 4)], [], Prices);
        result.Lines.Single().Tiers.Single().AverageGb.ShouldBe(3m);
        result.Total.ShouldBe(0.90m);
    }

    [Fact]
    public void TheMonthIsCutAtCoverThrough()
    {
        var result = CostCalculator.Compute(2026, 11, [U(20261101, "u1", StorageTier.Hot, 3)], [], Prices, coverThrough: 20261110);
        result.DaysCovered.ShouldBe(10);
        result.Lines.Single().Tiers.Single().AverageGb.ShouldBe(1m);
    }

    [Fact]
    public void SnapshotsOutsideTheMonthAreIgnored()
    {
        var result = CostCalculator.Compute(2026, 11, [U(20261031, "u1", StorageTier.Hot, 9), U(20261201, "u1", StorageTier.Hot, 9)], [], Prices);
        result.Lines.ShouldBeEmpty();
        result.DaysCovered.ShouldBe(0);
    }

    [Fact]
    public void ABytesWithoutAPriceAreCountedAsZeroAndNamed()
    {
        var result = CostCalculator.Compute(2026, 11, [U(20261101, "u1", StorageTier.Hot, 1, "MinIO")], [], Prices);
        result.Total.ShouldBe(0m);
        result.Lines.Single().Tiers.Single().Priced.ShouldBeFalse();
        result.Unpriced.ShouldBe(["MinIO/Hot"]);
    }

    [Fact]
    public void RestoresCostTheirGbAtTheSpeedPricePlusARequest()
    {
        var restores = new[] { new RestoreUse("u1", "AwsS3", RestoreSpeed.Standard, 2 * Gb), new RestoreUse("u1", "AwsS3", RestoreSpeed.Bulk, Gb) };
        var result = CostCalculator.Compute(2026, 11, [], restores, Prices);
        var line = result.Lines.Single();
        line.Restores.ShouldBe(2);
        line.RestoredGb.ShouldBe(3m);
        // 2*0.10 + 1*0.01 + two requests at 5/1000.
        line.Restore.ShouldBe(0.22m);
        line.Total.ShouldBe(0.22m);
    }

    [Fact]
    public void ScopesAreReportedSeparatelyAndTotalled()
    {
        var result = CostCalculator.Compute(2026, 11,
            [U(20261101, "b", StorageTier.Hot, 1), U(20261101, "a", StorageTier.Hot, 2), U(20261101, "a", StorageTier.Deep, 10)], [], Prices);
        result.Lines.Select(l => l.ScopeId).ShouldBe(["a", "b"]);
        result.Lines[0].Total.ShouldBe(0.60m + 0.30m);
        result.Total.ShouldBe(1.20m);
    }

    [Fact]
    public void EstimateRestoreMatchesTheReportMaths()
    {
        CostCalculator.EstimateRestore(Gb, RestoreSpeed.Expedited, Prices("AwsS3", StorageTier.Deep)!).ShouldBe(0.505m);
    }

    [Fact]
    public void EveryProviderAndTierHasAPlaceholderPrice()
    {
        foreach (var provider in new[] { PriceProviders.AwsS3, PriceProviders.MinIO, PriceProviders.S3Compatible, PriceProviders.Local })
            foreach (var tier in Enum.GetValues<StorageTier>())
                PriceDefaults.Rows.ShouldContain(r => r.Provider == provider && r.Tier == tier);
    }

    [Fact]
    public void OnlyAmazonDeepNeedsARestore()
    {
        ProviderTiers.Of("AwsS3", StorageTier.Deep)!.NeedsRestore.ShouldBeTrue();
        foreach (var provider in new[] { "MinIO", "S3Compatible", "Local" })
            ProviderTiers.Of(provider, StorageTier.Deep)!.NeedsRestore.ShouldBeFalse();
    }

    [Theory]
    [InlineData("AwsS3", StorageTier.Deep, "GLACIER", true)]
    [InlineData("AwsS3", StorageTier.Deep, "DEEP_ARCHIVE", true)]
    [InlineData("AwsS3", StorageTier.Cool, "GLACIER", false)]
    [InlineData("AwsS3", StorageTier.Hot, "STANDARD", true)]
    [InlineData("AwsS3", StorageTier.Hot, "NOPE", false)]
    [InlineData("MinIO", StorageTier.Deep, "GLACIER", false)]
    [InlineData("MinIO", StorageTier.Deep, null, true)]
    [InlineData("MinIO", StorageTier.Cool, "REDUCED_REDUNDANCY", true)]
    [InlineData("S3Compatible", StorageTier.Cool, "STANDARD_IA", true)]
    public void TierAndClassMustFitTheProvider(string provider, StorageTier tier, string? cls, bool ok) =>
        (ProviderTiers.Problem(provider, tier, cls) is null).ShouldBe(ok);

    [Fact]
    public void ARestoreWalksFromRequestedToReadyToExpired()
    {
        var r = RestoreRequest.Create(Guid.NewGuid(), 1, "k", Gb, RestoreSpeed.Standard, 7, "AwsS3", null, null, "ana", " why ", T0);
        r.Status.ShouldBe(RestoreStatus.Requested);
        r.Reason.ShouldBe("why");
        r.IsReadable(T0).ShouldBeFalse();

        r.Started(T0.AddMinutes(1));
        r.Status.ShouldBe(RestoreStatus.InProgress);
        r.BecameReady(T0.AddHours(4), T0.AddHours(4).AddDays(7));
        r.IsReadable(T0.AddDays(3)).ShouldBeTrue();
        r.IsReadable(T0.AddDays(8)).ShouldBeFalse();

        r.Expire(T0.AddDays(8));
        r.Status.ShouldBe(RestoreStatus.Expired);
        r.IsActive.ShouldBeFalse();
    }

    [Fact]
    public void AReadyRestoreCannotBeCancelledAndABadRestoreCannotBeCreated()
    {
        var r = RestoreRequest.Create(Guid.NewGuid(), 1, "k", 1, RestoreSpeed.Bulk, 1, "AwsS3", null, null, "ana", null, T0);
        r.BecameReady(T0, T0.AddDays(1));
        Should.Throw<DomainException>(() => r.Cancel(T0));
        Should.Throw<DomainException>(() => RestoreRequest.Create(Guid.NewGuid(), 1, "k", 1, RestoreSpeed.Bulk, 0, "AwsS3", null, null, "ana", null, T0));
    }

    [Fact]
    public void AFailedRestoreStaysFailed()
    {
        var r = RestoreRequest.Create(Guid.NewGuid(), 1, "k", 1, RestoreSpeed.Bulk, 3, "AwsS3", null, null, "ana", null, T0);
        r.Fail("object gone", T0);
        r.BecameReady(T0, T0.AddDays(1));
        r.Status.ShouldBe(RestoreStatus.Failed);
        r.Detail.ShouldBe("object gone");
    }
}
