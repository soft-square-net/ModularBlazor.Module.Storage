using Microsoft.EntityFrameworkCore;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Costs;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>The price table and the usage snapshots on a real (SQLite) database.</summary>
public sealed class CostStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
    private readonly StorageDatabase _database = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    private static UsageSnapshot Row(int day, string scope, long bytes, StorageTier tier = StorageTier.Hot) =>
        UsageSnapshot.Create(day, SnapshotScope.Unit, scope, tier, "MinIO", bytes, 1, Now);

    [Fact]
    public async Task ASnapshotOfADayIsReplacedNotAddedTo()
    {
        await using (var db = _database.For("acme"))
        {
            var store = new CostStore(db);
            await store.ReplaceSnapshotAsync(20261209, [Row(20261209, "u1", 100), Row(20261209, "u2", 50)], 20260101, Ct);
            await store.ReplaceSnapshotAsync(20261209, [Row(20261209, "u1", 300)], 20260101, Ct);
        }
        await using var read = _database.For("acme");
        var rows = await new CostStore(read).SnapshotsAsync(20261201, 20261231, SnapshotScope.Unit, Ct);
        rows.Select(r => (r.ScopeId, r.Bytes)).ShouldBe([("u1", 300L)]);
        (await new CostStore(read).HasSnapshotAsync(20261209, Ct)).ShouldBeTrue();
        (await new CostStore(read).HasSnapshotAsync(20261208, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task OldSnapshotsAreDroppedAndTheRangeIsReported()
    {
        await using var db = _database.For("acme");
        var store = new CostStore(db);
        (await store.SnapshotRangeAsync(Ct)).ShouldBeNull();
        await store.ReplaceSnapshotAsync(20240101, [Row(20240101, "u1", 1)], 20200101, Ct);
        await store.ReplaceSnapshotAsync(20261209, [Row(20261209, "u1", 2)], 20260101, Ct); // drops 2024

        (await store.SnapshotRangeAsync(Ct)).ShouldBe((20261209, 20261209));
    }

    [Fact]
    public async Task SnapshotsAreKeptPerTenant()
    {
        await using (var db = _database.For("acme"))
            await new CostStore(db).ReplaceSnapshotAsync(20261209, [Row(20261209, "u1", 1)], 20260101, Ct);

        await using var other = _database.For("other");
        (await new CostStore(other).HasSnapshotAsync(20261209, Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task APriceRowIsUniquePerProviderAndTier()
    {
        await using var db = _database.For("acme");
        db.PriceEntries.Add(PriceEntry.Create("MinIO", StorageTier.Hot, "USD", 0.02m, 0, 0, 0, 0, "mine", "ana", Now));
        db.PriceEntries.Add(PriceEntry.Create("MinIO", StorageTier.Hot, "USD", 0.03m, 0, 0, 0, 0, null, "ana", Now));
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task PricesKeepTheirDecimals()
    {
        await using (var db = _database.For("acme"))
        {
            db.PriceEntries.Add(PriceEntry.Create("AwsS3", StorageTier.Deep, "EUR", 0.00099m, 0.0025m, 0.02m, 0.03m, 0.05m, null, "ana", Now));
            await db.SaveChangesAsync(Ct);
        }
        await using var read = _database.For("acme");
        var price = (await new CostStore(read).PricesAsync(Ct)).Single();
        (price.StoragePerGbMonth, price.RestoreBulkPerGb, price.Currency).ShouldBe((0.00099m, 0.0025m, "EUR"));
    }
}
