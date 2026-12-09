using System.Net;
using System.Text;
using System.Text.Json;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Places;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>Places from other modules: ids, the deny lists that make a provider's rows read-only, and the HTTP exchange.</summary>
public sealed class PlaceTests
{
    private static readonly string[] Menu = ["archive~request-access", "archive~use-in-post"];

    private static PlaceEntry Row(string id, string kind = "file", params string[] commands) =>
        new(id, id, kind, 10, "image/png", null, null, null, null, null, null, null, [new("Licence", "CC-BY"), new("Credit", "")], commands);

    private static string[] Deny(object entry) =>
        (string[])entry.GetType().GetProperty("deny")!.GetValue(entry)!;

    [Fact]
    public void Provider_ids_are_prefixed_and_storage_ids_are_never_taken_for_them()
    {
        PlaceIds.Wrap("archive", "c:42").ShouldBe("archive~c:42");
        PlaceIds.Unwrap("archive~c:42").ShouldBe(("archive", "c:42"));
        PlaceIds.Unwrap("archive~a~b").ShouldBe(("archive", "a~b"));
        PlaceIds.Unwrap(Guid.NewGuid().ToString()).ShouldBeNull();
        PlaceIds.Unwrap("recycle-bin").ShouldBeNull();
        PlaceIds.Unwrap("~x").ShouldBeNull();
        PlaceIds.Unwrap(null).ShouldBeNull();
    }

    [Theory]
    [InlineData("Module.Archiving/central-archive", "Module.Archiving", "archiving")]
    [InlineData("Module.NewsRoom/place", "Module.NewsRoom", "newsroom")]
    public void The_provider_comes_from_the_dialog_id(string dialog, string module, string key)
    {
        var provider = PlaceProvider.From(dialog)!;
        provider.ModuleId.ShouldBe(module);
        provider.Key.ShouldBe(key);
        provider.Base.ShouldBe($"api/{key}/explorer");
    }

    [Fact]
    public void A_row_is_read_only_and_shows_only_the_commands_it_lists()
    {
        var row = PlaceMapper.Entry("archive", Row("a:1", "file", "open", "request-access"), Menu, ["storage:describe"]);

        var deny = Deny(row);
        deny.ShouldContain("rename");
        deny.ShouldContain("delete");
        deny.ShouldContain("moveTo");
        deny.ShouldContain("share");
        deny.ShouldContain("storage:describe");
        deny.ShouldContain("download");                 // not listed: a locked asset
        deny.ShouldContain("archive~use-in-post");      // not listed
        deny.ShouldNotContain("open");                  // listed
        deny.ShouldNotContain("archive~request-access");
        JsonSerializer.Serialize(row).ShouldContain("\"id\":\"archive~a:1\"");
    }

    [Fact]
    public void Details_rows_without_a_value_are_left_out()
    {
        var json = JsonSerializer.Serialize(PlaceMapper.Entry("archive", Row("a:1"), Menu, []));

        json.ShouldContain("Licence");
        json.ShouldNotContain("Credit");
    }

    [Fact]
    public void A_command_a_row_lists_is_not_denied_on_its_folder_because_the_menu_hides_what_the_folder_denies()
    {
        var listing = new PlaceListing(new("c:7", "Daily"), null, [Row("a:1", "file", "request-access"), Row("a:2")], null);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(PlaceMapper.Listing("archive", listing, Menu, [])));

        var folderDeny = doc.RootElement.GetProperty("folder").GetProperty("deny").EnumerateArray().Select(d => d.GetString()).ToList();
        folderDeny.ShouldNotContain("archive~request-access"); // a:1 lists it
        folderDeny.ShouldContain("archive~use-in-post");       // no row lists it
        var rows = doc.RootElement.GetProperty("items");
        rows[0].GetProperty("deny").EnumerateArray().Select(d => d.GetString()).ShouldNotContain("archive~request-access");
        rows[1].GetProperty("deny").EnumerateArray().Select(d => d.GetString()).ShouldContain("archive~request-access");
    }

    [Fact]
    public void A_listing_has_prefixed_ids_a_virtual_read_only_folder_and_a_crumb_for_the_place()
    {
        var listing = new PlaceListing(new("c:7", "Daily"), null, [Row("a:1")], null);

        var json = JsonSerializer.Serialize(PlaceMapper.Listing("archive", listing, Menu, []));

        using var doc = JsonDocument.Parse(json);
        var folder = doc.RootElement.GetProperty("folder");
        folder.GetProperty("id").GetString().ShouldBe("archive~c:7");
        folder.GetProperty("virtual").GetBoolean().ShouldBeTrue();
        var deny = folder.GetProperty("deny").EnumerateArray().Select(d => d.GetString()).ToList();
        deny.ShouldContain("upload");
        deny.ShouldContain("newFolder");
        deny.ShouldContain("archive~request-access"); // the folder lists no commands
        doc.RootElement.GetProperty("path")[0].GetProperty("id").GetString().ShouldBe("archive~c:7");
        doc.RootElement.GetProperty("items")[0].GetProperty("id").GetString().ShouldBe("archive~a:1");
    }

    [Fact]
    public void A_provider_command_keeps_its_own_name_only_in_its_own_place()
    {
        PlaceMapper.MenuId("archive", "request-access").ShouldBe("archive~request-access");
        PlaceMapper.MenuId("archive", "open").ShouldBe("open");
        PlaceMapper.MenuId("archive", "download").ShouldBe("download");
    }

    [Fact]
    public void The_extension_has_the_capability_name_modules_declare()
    {
        StorageExtensions.Place.ShouldBe("storage:place");
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.OriginalString, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return answer(request);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static PlaceApi Api(Fake fake) => new(new HttpClient(fake) { BaseAddress = new Uri("https://gateway.test/") }, PlaceProvider.From("Module.Archiving/x")!);

    [Fact]
    public async Task A_place_the_provider_does_not_offer_is_none()
    {
        foreach (var code in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.NoContent, HttpStatusCode.InternalServerError })
            (await Api(new Fake(_ => Json(code, "{}"))).GetPlaceAsync()).ShouldBeNull(code.ToString());
        (await Api(new Fake(_ => throw new HttpRequestException("down"))).GetPlaceAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task The_place_is_read_from_the_providers_route()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"id":"archive","name":"Central archive","icon":"archive","hasChildren":true,"menuItems":[{"id":"request-access","label":"Request access…"}]}"""));

        var place = await Api(fake).GetPlaceAsync();

        place!.Name.ShouldBe("Central archive");
        place.MenuItems!.Single().Id.ShouldBe("request-access");
        fake.Calls.Single().Url.ShouldBe("https://gateway.test/api/archiving/explorer/place");
    }

    [Fact]
    public async Task A_listing_asks_with_the_providers_own_ids()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"folder":{"id":"c:7","name":"Daily"},"items":[{"id":"a:1","name":"x.png","kind":"file","size":3}]}"""));

        var listing = await Api(fake).ListAsync("c:7", "cairo tower");

        listing.Items.Single().Name.ShouldBe("x.png");
        fake.Calls.Single().Url.ShouldBe("https://gateway.test/api/archiving/explorer/list?folderId=c%3A7&search=cairo%20tower");
    }

    [Fact]
    public async Task A_refusal_carries_the_providers_words()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.Forbidden, """{"title":"Forbidden","detail":"No active agreement."}"""));

        var ex = await Should.ThrowAsync<PlaceException>(() => Api(fake).ListAsync(null, null));

        ex.Message.ShouldBe("403: No active agreement.");
    }

    [Fact]
    public async Task A_command_posts_the_selection_and_reads_what_to_do_next()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"open":"https://s3.test/x","toast":{"text":"Sent","kind":"success"},"refresh":true}"""));

        var result = await Api(fake).CommandAsync(new PlaceCommandRequest("download", "c:7", [new("a:1", "x.png", "file")], null));

        result.Open.ShouldBe("https://s3.test/x");
        result.Toast!.Text.ShouldBe("Sent");
        result.Refresh.ShouldBe(true);
        fake.Calls.Single().Method.ShouldBe(HttpMethod.Post);
        fake.Calls.Single().Body!.ShouldContain("\"command\":\"download\"");
        fake.Calls.Single().Body!.ShouldContain("\"id\":\"a:1\"");
    }

    [Fact]
    public async Task A_command_on_several_files_reads_every_link_to_open()
    {
        var fake = new Fake(_ => Json(HttpStatusCode.OK, """{"open":"https://s3.test/a","opens":["https://s3.test/a","https://s3.test/b"]}"""));

        var result = await Api(fake).CommandAsync(new PlaceCommandRequest("open", "c:7", [new("a:1", "a.png", "file"), new("a:2", "b.png", "file")], null));

        result.Opens.ShouldBe(["https://s3.test/a", "https://s3.test/b"]);
    }

    [Fact]
    public async Task A_command_may_ask_the_user_first_and_is_sent_again_with_the_answer()
    {
        var calls = 0;
        var fake = new Fake(_ => Json(HttpStatusCode.OK, ++calls == 1
            ? """{"ask":{"dialog":"Module.Storage/pick-folder","parameters":{"rights":"create"},"title":"Choose a folder"}}"""
            : """{"refresh":true}"""));
        var api = Api(fake);

        var first = await api.CommandAsync(new PlaceCommandRequest("use-in-post", null, [new("a:1", "x.png", "file")], null));
        first.Ask!.Dialog.ShouldBe("Module.Storage/pick-folder");
        first.Ask.Parameters!.Value.GetProperty("rights").GetString().ShouldBe("create");

        var again = await api.CommandAsync(new PlaceCommandRequest("use-in-post", null, [new("a:1", "x.png", "file")], JsonDocument.Parse("""{"id":"f1"}""").RootElement));
        again.Refresh.ShouldBe(true);
        fake.Calls[1].Body!.ShouldContain("\"args\":{\"id\":\"f1\"}");
    }
}
