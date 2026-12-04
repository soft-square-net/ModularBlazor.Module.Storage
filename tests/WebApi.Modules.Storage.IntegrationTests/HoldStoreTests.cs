using soft.square.net.WebApi.Modules.Storage.Core.AccessControl;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Infrastructure.Data;

namespace soft.square.net.WebApi.Modules.Storage.IntegrationTests;

/// <summary>Holds, the version retention's candidates and the tier queue, on a real database.</summary>
public sealed class HoldStoreTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private readonly StorageDatabase _database = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _database.Dispose();

    private static FileVersion Version(DateTimeOffset at) => FileVersion.Create($"t/acme/2026/12/{Guid.NewGuid():N}", 5, "text/plain", "ana", at);

    [Fact]
    public async Task HoldsAreFoundByFileByReferenceAndBelowAFolder()
    {
        Item folder, other, file;
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            var root = await store.EnsureAsync(c => store.TopFolderAsync(FolderRole.Root, c), () => Item.CreateTop("acme", FolderRole.Root, "Files", [], Now), Ct);
            folder = Item.CreateFolder(root, "photos", "ana", Now);
            other = Item.CreateFolder(root, "other", "ana", Now);
            file = Item.CreateFile(folder, "lead.jpg", "ana", Version(Now), Now);
            store.Add(folder);
            store.Add(other);
            store.Add(file);
            store.Add(Hold.Place(file.Id, null, "content", "post:42", null, false, "svc", Now));
            await store.SaveAsync(Ct);
        }

        await using var read = _database.For("acme");
        var reader = new StorageStore(read);
        (await reader.HoldsOfAsync([file.Id], Ct)).Single().Reference.ShouldBe("post:42");
        (await reader.HoldsByReferenceAsync("content", "post:42", Ct)).Count.ShouldBe(1);
        (await reader.AnyHeldBelowAsync(folder, Ct)).ShouldBeTrue();
        (await reader.AnyHeldBelowAsync(other, Ct)).ShouldBeFalse();

        await using var globex = _database.For("globex");
        (await new StorageStore(globex).HoldsOfAsync([file.Id], Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRetentionFindsFilesWithManyOrOldVersions()
    {
        Item many, old, single;
        await using (var db = _database.For("acme"))
        {
            var store = new StorageStore(db);
            var root = await store.EnsureAsync(c => store.TopFolderAsync(FolderRole.Root, c), () => Item.CreateTop("acme", FolderRole.Root, "Files", [], Now), Ct);
            many = Item.CreateFile(root, "many.txt", "ana", Version(Now), Now);
            for (var i = 0; i < 3; i++) many.AddVersion(Version(Now.AddDays(i + 1)), "ana", Now.AddDays(i + 1));
            old = Item.CreateFile(root, "old.txt", "ana", Version(Now.AddDays(-90)), Now.AddDays(-90));
            old.AddVersion(Version(Now), "ana", Now);
            single = Item.CreateFile(root, "single.txt", "ana", Version(Now.AddDays(-90)), Now.AddDays(-90));
            store.Add(many);
            store.Add(old);
            store.Add(single);
            var blob = Blob.Create("t/acme/move", "", 5, Now);
            blob.RequestTier(StorageTier.Cool);
            store.Add(blob);
            store.Add(Blob.Create("t/acme/stay", "", 5, Now));
            await store.SaveAsync(Ct);
        }

        await using var read = _database.For("acme");
        var reader = new StorageStore(read);
        (await reader.FilesWithEarlierVersionsAsync([], 3, null, 10, Ct)).Select(f => f.Name).ShouldBe(["many.txt"]);
        (await reader.FilesWithEarlierVersionsAsync([], 10, Now.AddDays(-30), 10, Ct)).Select(f => f.Name).ShouldBe(["old.txt"]);
        (await reader.FilesWithEarlierVersionsAsync([many.Id], 2, null, 10, Ct)).Select(f => f.Name).ShouldBe(["old.txt"]);
        (await reader.BlobsToMoveAsync(10, Ct)).Select(b => b.Id).ShouldBe(["t/acme/move"]);
    }
}
