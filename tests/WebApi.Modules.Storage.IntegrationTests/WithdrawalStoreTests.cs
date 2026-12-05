using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>MD3a on a real database: withdrawals are saved with their file, loaded with it, and kept after reinstatement.</summary>
public sealed class WithdrawalStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    private readonly StorageDatabase _database = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task AWithdrawalIsLoadedWithItsFileAndKeptAsHistory()
    {
        Item file;
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            var root = await store.EnsureAsync(c => store.TopFolderAsync(FolderRole.Root, c), () => Item.CreateTop("acme", FolderRole.Root, "Files", [], Now), Ct);
            file = Item.CreateFile(root, "lead.jpg", "ana", FileVersion.Create($"t/acme/2026/12/{Guid.NewGuid():N}", 5, "image/jpeg", "ana", Now), Now);
            store.Add(file);
            await store.SaveAsync(Ct);
            file.Withdraw(null, WithdrawalReason.Legal, "court order", "ana", Now);
            store.Add(Rendition.Create($"{file.Current!.BlobKey}.r0a1b2c3d4e5f.640x360.webp", file.Id, "0a1b2c3d4e5f", "", 3, Now));
            await store.SaveAsync(Ct);
        }

        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            var loaded = (await store.ChainAsync(file.Id, Ct))![^1];
            loaded.IsWithdrawn(1).ShouldBeTrue();
            var withdrawal = loaded.Withdrawals.Single();
            (withdrawal.Reason, withdrawal.Note, withdrawal.FileVersion).ShouldBe((WithdrawalReason.Legal, "court order", (int?)null));
            (await store.RenditionsOfAsync(file.Id, Ct)).Count.ShouldBe(1);
            loaded.Reinstate(null, "lee", Now.AddHours(1));
            await store.SaveAsync(Ct);
        }

        await using var read = _database.For("acme");
        var again = (await new StorageStore(read).ItemsAsync([file.Id], Ct)).Single();
        again.IsWithdrawn(1).ShouldBeFalse();
        again.Withdrawals.Single().ReinstatedBy.ShouldBe("lee");
    }
}
