using System.Net;
using System.Text;
using System.Text.Json;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>
/// The save-to-folder dialog (Module.Storage/save-file): the content it is given, the name as Storage keeps it, the item
/// a name would replace, and the upload (taken names refused or replaced, chunks in order, a failed upload cancelled).
/// </summary>
public sealed class SaveFileTests
{
    [Fact]
    public void Content_is_text_as_utf8_else_base64()
    {
        SaveFile.Content("قالب {}", null).ShouldBe(Encoding.UTF8.GetBytes("قالب {}"));
        SaveFile.Content(null, Convert.ToBase64String([1, 2, 3])).ShouldBe(new byte[] { 1, 2, 3 });
        SaveFile.Content("", "AQID").ShouldBeEmpty(); // text wins, even empty
        SaveFile.Content(null, "not base64!").ShouldBeNull();
        SaveFile.Content(null, null).ShouldBeNull();
    }

    [Theory]
    [InlineData("  Front page.template.json  ", "Front page.template.json")]
    [InlineData("report. . ", "report")]
    [InlineData(null, "")]
    public void Clean_trims_as_storage_does(string? name, string expected) => SaveFile.Clean(name).ShouldBe(expected);

    [Theory]
    [InlineData("", SaveFile.NameProblem.Empty)]
    [InlineData("a/b.json", SaveFile.NameProblem.Characters)]
    [InlineData("a:b.json", SaveFile.NameProblem.Characters)]
    [InlineData("con.json", SaveFile.NameProblem.ReservedName)]
    [InlineData("LPT1", SaveFile.NameProblem.ReservedName)]
    internal void Check_refuses_what_the_api_refuses(string name, SaveFile.NameProblem problem) => SaveFile.Check(name).ShouldBe(problem);

    [Fact]
    public void Check_takes_a_valid_name_and_refuses_a_long_one()
    {
        SaveFile.Check("الصفحة الأولى.template.json").ShouldBeNull();
        SaveFile.Check(new string('a', 256)).ShouldBe(SaveFile.NameProblem.TooLong);
    }

    [Fact]
    public void Existing_ignores_case_as_storage_compares()
    {
        var file = Item("Front.template.json", ItemKind.File);
        var folder = Folder(rights: SaveFile.CreateFiles, file, Item("Archive", ItemKind.Folder));

        SaveFile.Existing(folder, "FRONT.TEMPLATE.JSON").ShouldBeSameAs(file);
        SaveFile.Existing(folder, "archive")!.Kind.ShouldBe(ItemKind.Folder);
        SaveFile.Existing(folder, "other.json").ShouldBeNull();
        SaveFile.Existing(null, "Front.template.json").ShouldBeNull();
    }

    [Fact]
    public void CanAdd_needs_create_files_on_the_folder()
    {
        SaveFile.CanAdd(Folder(rights: SaveFile.CreateFiles | 0x1)).ShouldBeTrue();
        SaveFile.CanAdd(Folder(rights: 0x1)).ShouldBeFalse();
        SaveFile.CanAdd(null).ShouldBeFalse();
    }

    [Fact]
    public async Task Upload_sends_the_chunks_in_order_then_completes()
    {
        var api = new FakeStorage(chunkSize: 4);
        var bytes = Encoding.UTF8.GetBytes("0123456789");

        var file = await SaveFile.UploadAsync(api.Client, api.FolderId, "d.json", "application/json", bytes, replace: false);

        file.Name.ShouldBe("d.json");
        api.Started!.Value.GetProperty("conflict").GetString().ShouldBe("Fail");
        api.Started!.Value.GetProperty("size").GetInt64().ShouldBe(10);
        api.Started!.Value.GetProperty("contentType").GetString().ShouldBe("application/json");
        api.Chunks.ShouldBe(["0:4", "4:4", "8:2"]);
        api.Completed.ShouldBeTrue();
        api.Cancelled.ShouldBeFalse();
    }

    [Fact]
    public async Task Replace_asks_storage_for_a_new_version()
    {
        var api = new FakeStorage(chunkSize: 1024);

        await SaveFile.UploadAsync(api.Client, api.FolderId, "d.json", null, [1], replace: true);

        api.Started!.Value.GetProperty("conflict").GetString().ShouldBe("Replace");
    }

    [Fact]
    public async Task A_taken_name_is_a_409_before_any_byte_is_sent()
    {
        var api = new FakeStorage(chunkSize: 1024) { StartStatus = HttpStatusCode.Conflict };

        var refused = await Should.ThrowAsync<StorageApiException>(() =>
            SaveFile.UploadAsync(api.Client, api.FolderId, "d.json", null, [1, 2], replace: false));

        refused.StatusCode.ShouldBe(409);
        api.Chunks.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_upload_is_cancelled()
    {
        var api = new FakeStorage(chunkSize: 1024) { CompleteStatus = HttpStatusCode.Forbidden };

        await Should.ThrowAsync<StorageApiException>(() =>
            SaveFile.UploadAsync(api.Client, api.FolderId, "d.json", null, [1, 2], replace: true));

        api.Cancelled.ShouldBeTrue();
    }

    private static ItemDto Item(string name, ItemKind kind) => new() { Id = Guid.NewGuid(), Name = name, Kind = kind };

    private static FolderView Folder(int rights, params ItemDto[] items) =>
        new() { Folder = new ItemDto { Id = Guid.NewGuid(), Name = "Designs", Kind = ItemKind.Folder, Rights = rights }, Items = items };

    /// <summary>Storage's upload routes, answered in memory.</summary>
    private sealed class FakeStorage(int chunkSize) : HttpMessageHandler
    {
        private static readonly Guid UploadId = Guid.NewGuid();

        public Guid FolderId { get; } = Guid.NewGuid();
        public HttpStatusCode StartStatus { get; init; } = HttpStatusCode.Created;
        public HttpStatusCode CompleteStatus { get; init; } = HttpStatusCode.OK;
        public JsonElement? Started { get; private set; }
        public List<string> Chunks { get; } = [];
        public bool Completed { get; private set; }
        public bool Cancelled { get; private set; }

        public StorageClient Client => new(new HttpClient(this) { BaseAddress = new Uri("https://gateway.test/") });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/uploads", StringComparison.Ordinal))
            {
                Started = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
                if (StartStatus != HttpStatusCode.Created) return Problem(StartStatus);
                return Json(HttpStatusCode.Created, new
                {
                    id = UploadId, folderId = FolderId, name = Started.Value.GetProperty("name").GetString(),
                    size = Started.Value.GetProperty("size").GetInt64(), chunkSize, received = 0, conflict = "Fail",
                    expiresAt = DateTimeOffset.UtcNow.AddHours(1),
                });
            }
            if (request.Method == HttpMethod.Put && path.EndsWith("/chunks", StringComparison.Ordinal))
            {
                var offset = request.RequestUri.Query.Split("offset=")[1].Split('&')[0];
                var form = (MultipartFormDataContent)request.Content!;
                var length = (await form.Single().ReadAsByteArrayAsync(ct)).Length;
                Chunks.Add($"{offset}:{length}");
                return Json(HttpStatusCode.OK, new { id = UploadId, folderId = FolderId, name = "d.json", size = 0, chunkSize, received = 0,
                    conflict = "Fail", expiresAt = DateTimeOffset.UtcNow });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/complete", StringComparison.Ordinal))
            {
                if (CompleteStatus != HttpStatusCode.OK) return Problem(CompleteStatus);
                Completed = true;
                return Json(HttpStatusCode.OK, new { id = Guid.NewGuid(), kind = "File", role = "Normal", name = "d.json", size = 10,
                    currentVersion = 1, ownerId = "u", createdBy = "u", modifiedBy = "u" });
            }
            if (request.Method == HttpMethod.Delete)
            {
                Cancelled = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        private static HttpResponseMessage Problem(HttpStatusCode status) =>
            new(status) { Content = new StringContent($$"""{"status":{{(int)status}},"detail":"no"}""", Encoding.UTF8, "application/problem+json") };
    }
}
