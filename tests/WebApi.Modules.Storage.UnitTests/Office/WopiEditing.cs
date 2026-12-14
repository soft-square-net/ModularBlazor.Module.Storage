using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using soft.square.net.WebApi.Modules.Storage.UnitTests.UseCases;
using soft.square.net.WebApi.Modules.Storage.UseCases.Office;
using soft.square.net.WebApi.Modules.Storage.UseCases.Processing;
using soft.square.net.WebApi.Modules.Storage.UseCases.Sharing;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Office;

/// <summary>Editing through WOPI: locks, saves into the editing session's version, Save As and rename.</summary>
public sealed class WopiEditing
{
    private readonly HandlerFixture _f = new();
    private readonly IOfficeTickets _tickets = Substitute.For<IOfficeTickets>();
    private readonly IOfficeEngine _engine = Substitute.For<IOfficeEngine>();
    private readonly IFileScanner _scanner = Substitute.For<IFileScanner>();
    private readonly IStorageWork _work = Substitute.For<IStorageWork>();
    private readonly StorageOptions _options = new() { Office = { Url = "https://office.example.com" } };
    private readonly Item _root;
    private readonly Item _file;
    private WopiLock? _lock;

    public WopiEditing()
    {
        _root = _f.Put(Root(Allow(PrincipalKind.User, "ana", StorageRights.Modify), Allow(PrincipalKind.User, "reader", StorageRights.ReadAndExecute),
            Allow(PrincipalKind.User, "ben", StorageRights.Modify)));
        _file = _f.Put(File(_root, "report.docx"));
        _f.Scopes.UserHasPermissionAsync(Arg.Any<string>(), StoragePermissions.Access, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(true);
        _tickets.Unprotect("ana").Returns(new OfficeTicket("acme", _file.Id, "ana", "Ana", "s1", "https://app.example.com"));
        _tickets.Unprotect("ben").Returns(new OfficeTicket("acme", _file.Id, "ben", "Ben", "s3", "https://app.example.com"));
        _tickets.Unprotect("reader").Returns(new OfficeTicket("acme", _file.Id, "reader", "Reader", "s2", null));
        _tickets.WopiSource("acme", Arg.Any<Guid>()).Returns(call => new Uri($"http://gateway/api/storage/wopi/acme/files/{call.ArgAt<Guid>(1)}"));
        _tickets.Protect(Arg.Any<OfficeTicket>(), Arg.Any<TimeSpan>()).Returns("new/token");
        _engine.ActionAsync("docx", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new OfficeAction(call.ArgAt<string>(1) == "edit" ? "edit" : "view", "docx", "https://office.example.com/browser/1/cool.html?"));

        // The store keeps one lock in memory.
        _f.Store.WopiLockAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call => _lock?.Id == call.Arg<Guid>() ? _lock : null);
        _f.Store.TryAddWopiLockAsync(Arg.Any<WopiLock>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (_lock is not null) return false;
            _lock = call.Arg<WopiLock>();
            return true;
        });
        _f.Store.When(s => s.Remove(Arg.Any<WopiLock>())).Do(_ => _lock = null);
        _f.Store.UsageAsync(Arg.Any<CancellationToken>()).Returns((0L, 0L));
    }

    private WopiAccess Wopi => new(_tickets, _f.Store, _f.Caller, _f.Tenant);
    private WopiWrites Writes => new(_f.Store, _f.Stores, _scanner, _work, _f.Tenant, Options.Create(_options));

    private async Task<WopiLockAnswer> LockAsync(WopiLockOperation operation, string? value, string token = "ana", string? old = null)
    {
        var result = await new WopiLockHandler(Wopi, _f.Store, _f.Caller).Handle(new WopiLockCommand(_file.Id, token, operation, value, old), HandlerFixture.Ct);
        result.IsSuccess.ShouldBeTrue();
        return result.Value;
    }

    private async Task<Result<WopiSaveAnswer>> SaveAsync(string? lockId, bool autosave, long length = 20, string token = "ana", string? timestamp = null)
    {
        using var data = new MemoryStream(new byte[length]);
        return await new PutWopiFileHandler(Wopi, _f.Store, _f.Caller, Writes)
            .Handle(new PutWopiFileCommand(_file.Id, token, lockId, data, length, autosave, timestamp), HandlerFixture.Ct);
    }

    private ValueTask<Result<WopiRelativeAnswer>> SaveAsAsync(string? suggested, string? relative, bool overwrite = false)
    {
        var data = new MemoryStream(new byte[5]);
        return new PutRelativeWopiFileHandler(Wopi, _f.Store, _f.Caller, Writes, _tickets, Options.Create(_options))
            .Handle(new PutRelativeWopiFileCommand(_file.Id, "ana", suggested, relative, overwrite, data, 5), HandlerFixture.Ct);
    }

    [Fact]
    public async Task AWriterOpensTheFileToEditAndCheckFileInfoSaysSo()
    {
        _f.Scopes.UserId.Returns("ana");
        var session = await new OpenOfficeSessionHandler(_f.Access, _f.Store, _engine, _tickets, _f.Tenant, _f.Caller, Substitute.For<ICallerProfile>(),
            Options.Create(_options)).Handle(new OpenOfficeSessionCommand(_file.Id, null, null), HandlerFixture.Ct);
        session.Value.Mode.ShouldBe("edit");

        var info = (await new CheckFileInfoHandler(Wopi).Handle(new CheckFileInfoQuery(_file.Id, "ana"), HandlerFixture.Ct)).Value;
        info.UserCanWrite.ShouldBeTrue();
        info.ReadOnly.ShouldBeFalse();
        info.SupportsLocks.ShouldBeTrue();
        info.SupportsUpdate.ShouldBeTrue();
        info.UserCanRename.ShouldBeTrue();
        info.UserCanNotWriteRelative.ShouldBeFalse();
        info.HideSaveOption.ShouldBeFalse();
        info.LastModifiedTime.ShouldBe("2026-11-23T09:00:00.000Z");

        var reader = (await new CheckFileInfoHandler(Wopi).Handle(new CheckFileInfoQuery(_file.Id, "reader"), HandlerFixture.Ct)).Value;
        reader.UserCanWrite.ShouldBeFalse();
        reader.UserCanRename.ShouldBeFalse();
        reader.UserCanNotWriteRelative.ShouldBeTrue();
    }

    [Fact]
    public async Task OneSessionHoldsTheLockOthersGetItsId()
    {
        (await LockAsync(WopiLockOperation.Lock, "L1")).Granted.ShouldBeTrue();
        (await LockAsync(WopiLockOperation.Lock, "L1")).Granted.ShouldBeTrue(); // the same session again: a refresh

        var other = await LockAsync(WopiLockOperation.Lock, "L2");
        other.Granted.ShouldBeFalse();
        other.Lock.ShouldBe("L1");
        (await LockAsync(WopiLockOperation.GetLock, null)).Lock.ShouldBe("L1");
        (await LockAsync(WopiLockOperation.Unlock, "L2")).Granted.ShouldBeFalse();
        (await LockAsync(WopiLockOperation.RefreshLock, "L1")).Granted.ShouldBeTrue();

        (await LockAsync(WopiLockOperation.UnlockAndRelock, "L3", old: "L1")).Granted.ShouldBeTrue();
        (await LockAsync(WopiLockOperation.Unlock, "L3")).Granted.ShouldBeTrue();
        _lock.ShouldBeNull();
        (await LockAsync(WopiLockOperation.GetLock, null)).Lock.ShouldBe("");
    }

    [Fact]
    public async Task PeopleEditingTogetherShareTheLockAndEachMaySave()
    {
        // The editor runs one session per file and uses one lock id for it, whoever's token a call carries.
        (await LockAsync(WopiLockOperation.Lock, "L1")).Granted.ShouldBeTrue();
        (await LockAsync(WopiLockOperation.Lock, "L1", token: "ben")).Granted.ShouldBeTrue();

        (await SaveAsync("L1", autosave: true)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
        (await SaveAsync("L1", autosave: true, length: 30, token: "ben")).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);

        _file.Versions.Count.ShouldBe(2);          // one working version for the session
        _file.Current!.CreatedBy.ShouldBe("ben");  // in the name of whoever saved last
    }

    [Fact]
    public async Task AnExpiredLockIsNoLock()
    {
        _lock = WopiLock.Take(_file.Id, "old", "bob", Now - TimeSpan.FromHours(1));

        (await LockAsync(WopiLockOperation.GetLock, null)).Lock.ShouldBe("");
        (await LockAsync(WopiLockOperation.Lock, "L1")).Granted.ShouldBeTrue();
        _lock!.Value.ShouldBe("L1");
        _lock.UserId.ShouldBe("ana");
    }

    [Fact]
    public async Task AReaderCannotLock()
    {
        var answer = await LockAsync(WopiLockOperation.Lock, "L1", token: "reader");

        answer.Granted.ShouldBeFalse();
        _lock.ShouldBeNull();
    }

    [Fact]
    public async Task AutosavesGoIntoOneVersionAndASaveTheUserAskedForClosesIt()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");
        var first = _file.Versions.Single().BlobKey;

        (await SaveAsync("L1", autosave: true)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
        _file.Versions.Count.ShouldBe(2); // the session's version
        _file.CurrentVersion.ShouldBe(2);
        var autosaved = _file.Current!.BlobKey;

        (await SaveAsync("L1", autosave: true, length: 30)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
        _file.Versions.Count.ShouldBe(2); // overwritten, not added
        _file.Size.ShouldBe(30);
        _file.Current!.BlobKey.ShouldNotBe(autosaved);
        await _f.Store.Received().BlobsAsync(Arg.Is<IReadOnlyCollection<string>>(k => k.Contains(autosaved)), Arg.Any<CancellationToken>());

        (await SaveAsync("L1", autosave: false)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved); // the user's Save: into the version, closing it
        _file.Versions.Count.ShouldBe(2);
        (await SaveAsync("L1", autosave: true)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
        _file.Versions.Count.ShouldBe(3);
        _file.Versions.First().BlobKey.ShouldBe(first); // the version the session started from is kept
        _f.Store.Received(4).Add(Arg.Any<Blob>());
    }

    [Fact]
    public async Task AnAutosaveNeverOverwritesAHeldVersion()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");
        await SaveAsync("L1", autosave: true);
        var pinned = _file.Current!.BlobKey;
        // A published post pins version 2 (MD2): its bytes must stay what readers see.
        var hold = soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate.Hold.Place(_file.Id, 2, "content", "post:42", null, false, "svc", Now);
        _f.Store.HoldsOfAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns([hold]);

        (await SaveAsync("L1", autosave: true, length: 30)).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);

        _file.Versions.Count.ShouldBe(3); // a new version, not an overwrite
        _file.Versions.Single(v => v.Number == 2).BlobKey.ShouldBe(pinned);
    }

    [Fact]
    public async Task ASaveReleasesTheBytesItOverwrites()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");
        await SaveAsync("L1", autosave: true);
        var blob = Blob.Create(_file.Current!.BlobKey, "", 20, Now);
        _f.Store.BlobsAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([blob]);

        await SaveAsync("L1", autosave: true);

        blob.References.ShouldBe(0);
    }

    [Fact]
    public async Task ASaveAnswersTheNewVersionAndItsTime()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");

        var answer = (await SaveAsync("L1", autosave: true)).Value;

        answer.Version.ShouldBe($"{_file.Id:N}-2-{Now.ToUnixTimeMilliseconds()}");
        answer.LastModifiedTime.ShouldBe("2026-11-23T09:00:00.000Z");
        answer.Lock.ShouldBe("L1");
    }

    [Fact]
    public async Task ASaveWithoutTheLockIsRefusedWithTheLockItLacks()
    {
        (await SaveAsync(null, autosave: false)).Value.ShouldBe(new WopiSaveAnswer(WopiSaveOutcome.LockMismatch, ""));
        await LockAsync(WopiLockOperation.Lock, "L1");
        (await SaveAsync("L2", autosave: false)).Value.ShouldBe(new WopiSaveAnswer(WopiSaveOutcome.LockMismatch, "L1"));
        _file.Versions.Count.ShouldBe(1);
        await _f.Blobs.DidNotReceiveWithAnyArgs().StartUploadAsync(default!, default!, default);
    }

    [Fact]
    public async Task AnEmptyFileMayBeWrittenWithoutALock()
    {
        var empty = _f.Put(Item.CreateFile(_root, "new.docx", "ana", FileVersion.Create("t/acme/empty", 0, "x", "ana", Now), Now));
        _tickets.Unprotect("new").Returns(new OfficeTicket("acme", empty.Id, "ana", "Ana", "s3", null));
        using var data = new MemoryStream(new byte[3]);

        var result = await new PutWopiFileHandler(Wopi, _f.Store, _f.Caller, Writes)
            .Handle(new PutWopiFileCommand(empty.Id, "new", null, data, 3, false, null), HandlerFixture.Ct);

        result.Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
        empty.Size.ShouldBe(3);
    }

    [Fact]
    public async Task ASaveOverAFileThatChangedMeanwhileIsStale()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");

        (await SaveAsync("L1", autosave: true, timestamp: "2026-11-23T08:00:00.000Z")).Value.Outcome.ShouldBe(WopiSaveOutcome.Stale);
        (await SaveAsync("L1", autosave: true, timestamp: "2026-11-23T09:00:00.000Z")).Value.Outcome.ShouldBe(WopiSaveOutcome.Saved);
    }

    [Fact]
    public async Task AnUploadOverTheSessionsVersionStartsANewOne()
    {
        await LockAsync(WopiLockOperation.Lock, "L1");
        await SaveAsync("L1", autosave: true);
        _file.AddVersion(FileVersion.Create("t/acme/uploaded", 7, "x", "bob", Now), "bob", Now); // someone uploads version 3

        await SaveAsync("L1", autosave: true);

        _file.Versions.Count.ShouldBe(4);
        _file.Versions.Single(v => v.Number == 3).BlobKey.ShouldBe("t/acme/uploaded");
    }

    [Fact]
    public async Task AReaderCannotSaveAndNeitherCanATooLargeDocument()
    {
        (await SaveAsync(null, autosave: false, token: "reader")).Status.ShouldBe(ResultStatus.Forbidden);

        _options.Office.MaxFileSize = 10;
        await LockAsync(WopiLockOperation.Lock, "L1");
        (await SaveAsync("L1", autosave: false)).Value.Outcome.ShouldBe(WopiSaveOutcome.TooLarge);
    }

    [Fact]
    public async Task AFullQuotaRefusesTheSave()
    {
        _options.Default.Quota = 25;
        _f.Store.UsageAsync(Arg.Any<CancellationToken>()).Returns((10L, 0L));
        await LockAsync(WopiLockOperation.Lock, "L1");

        (await SaveAsync("L1", autosave: false)).Status.ShouldBe(ResultStatus.Error);
    }

    [Fact]
    public async Task SaveAsWithAnExtensionMakesAFileNextToThisOne()
    {
        var result = await SaveAsAsync(".pdf", null);

        result.Value.Outcome.ShouldBe(WopiRelativeOutcome.Created);
        result.Value.Name.ShouldBe("report.pdf");
        var made = _f.Items.Single(i => i.Name == "report.pdf");
        made.ParentId.ShouldBe(_root.Id);
        made.ContentType.ShouldBe("application/pdf");
        made.Size.ShouldBe(5);
        result.Value.Url!.AbsoluteUri.ShouldBe($"http://gateway/api/storage/wopi/acme/files/{made.Id}?access_token=new%2Ftoken");
        _tickets.Received(1).Protect(Arg.Is<OfficeTicket>(t => t.ItemId == made.Id && t.UserId == "ana" && t.SessionId == "s1"), TimeSpan.FromHours(10));
    }

    [Fact]
    public async Task SaveAsATakenNameOffersAFreeOneUnlessAskedToOverwrite()
    {
        var other = _f.Put(File(_root, "copy.docx"));

        var taken = (await SaveAsAsync(null, "copy.docx")).Value;
        taken.Outcome.ShouldBe(WopiRelativeOutcome.NameTaken);
        taken.ValidTarget.ShouldNotBeNull();
        taken.ValidTarget.ShouldNotBe("copy.docx");

        (await SaveAsAsync(null, "copy.docx", overwrite: true)).Value.Outcome.ShouldBe(WopiRelativeOutcome.Created);
        other.Versions.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SaveAsDoesNotOverwriteAFileOpenForEditing()
    {
        var other = _f.Put(File(_root, "copy.docx"));
        _lock = WopiLock.Take(other.Id, "theirs", "bob", Now);

        var answer = (await SaveAsAsync(null, "copy.docx", overwrite: true)).Value;

        answer.Outcome.ShouldBe(WopiRelativeOutcome.Locked);
        answer.Lock.ShouldBe("theirs");
    }

    [Fact]
    public async Task SaveAsTakesUtf7Names()
    {
        (await SaveAsAsync(null, "+BioGQgYxBkoGMQ-.docx")).Value.Name.ShouldBe("تقرير.docx");
        (await SaveAsAsync(null, "bad:name.docx")).Value.Outcome.ShouldBe(WopiRelativeOutcome.InvalidName);
    }

    [Fact]
    public async Task RenameKeepsTheExtensionAndAnswersTheNameWithoutIt()
    {
        var result = await new RenameWopiFileHandler(Wopi, _f.Store, _f.Caller).Handle(new RenameWopiFileCommand(_file.Id, "ana", null, "summary"), HandlerFixture.Ct);

        result.Value.ShouldBe(new WopiRenameAnswer(WopiRenameOutcome.Renamed, "summary", LastModifiedTime: "2026-11-23T09:00:00.000Z"));
        _file.Name.ShouldBe("summary.docx");
    }

    [Fact]
    public async Task RenameNeedsTheLockAndAFreeName()
    {
        _f.Put(File(_root, "taken.docx"));
        _lock = WopiLock.Take(_file.Id, "L1", "ana", Now);
        var handler = new RenameWopiFileHandler(Wopi, _f.Store, _f.Caller);

        (await handler.Handle(new RenameWopiFileCommand(_file.Id, "ana", "L2", "x"), HandlerFixture.Ct)).Value.Outcome.ShouldBe(WopiRenameOutcome.Locked);
        (await handler.Handle(new RenameWopiFileCommand(_file.Id, "ana", "L1", "taken"), HandlerFixture.Ct)).Value.Outcome.ShouldBe(WopiRenameOutcome.InvalidName);
        (await handler.Handle(new RenameWopiFileCommand(_file.Id, "reader", "L1", "x"), HandlerFixture.Ct)).Status.ShouldBe(ResultStatus.Forbidden);
        _file.Name.ShouldBe("report.docx");
    }

    [Theory]
    [InlineData("report.docx", "report.docx")]
    [InlineData("Hi Mom -+Jjo--!", "Hi Mom -☺-!")]
    [InlineData("a+-b", "a+b")]
    [InlineData("a+b.docx", "a+b.docx")] // not UTF-7: taken as it is
    [InlineData("+BioGQgYxBkoGMQ-.docx", "تقرير.docx")]
    [InlineData("%D8%AA.docx", "ت.docx")]
    public void HeaderNamesAreDecoded(string header, string name) => OfficeFiles.HeaderName(header).ShouldBe(name);
}
