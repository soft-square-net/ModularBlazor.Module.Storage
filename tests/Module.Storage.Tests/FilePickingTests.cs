using System.Globalization;
using System.Text.Json;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.Pages;
using soft.square.net.Share.All.Localization;
using soft.square.net.WebApi.Modules.Storage.Client;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>Choosing files in the explorer (dialog Module.Storage/pick-files): the caller's rules and the selection.</summary>
public sealed class FilePickingTests
{
    private const string A = "folder-a";
    private const string B = "folder-b";

    private static ItemDto File(string name, string type, ScanStatus scan = ScanStatus.Clean) =>
        new() { Id = Guid.NewGuid(), Name = name, Kind = ItemKind.File, ContentType = type, Scan = scan };

    private static readonly ItemDto Photo = File("photo.png", "image/png");
    private static readonly ItemDto Second = File("second.jpg", "image/jpeg");
    private static readonly ItemDto Document = File("letter.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document");

    private static FilePicking Picking(bool multiple = false, string[]? accept = null, bool publicOnly = false) =>
        new(multiple, accept ?? [], publicOnly, null);

    private static void Show(FilePicking picking, string place, bool filtered, params ItemDto[] files) =>
        picking.Listed(place, files.Select(f => (f, false, (string?)null)), filtered);

    private static string[] Names(FilePicking picking) => [.. picking.Chosen.Select(c => c.File.Name)];

    [Fact]
    public void Single_mode_chooses_the_one_selected_file()
    {
        var picking = Picking();
        Show(picking, A, false, Photo, Second);

        picking.Select(A, [Photo.Id]);
        Names(picking).ShouldBe(["photo.png"]);
        picking.Select(A, [Second.Id]);
        Names(picking).ShouldBe(["second.jpg"]);
        picking.Select(A, [Photo.Id, Second.Id]); // two selected (to move them): no choice
        picking.Chosen.ShouldBeEmpty();
        picking.Select(A, [Guid.NewGuid()]); // a folder
        picking.Chosen.ShouldBeEmpty();
    }

    [Fact]
    public void A_file_the_caller_does_not_accept_is_never_chosen()
    {
        var picking = Picking(multiple: true, accept: ["image/*"]);
        Show(picking, A, false, Photo, Document);

        picking.Select(A, [Document.Id]);
        picking.Chosen.ShouldBeEmpty();
        picking.Refused.ShouldBe("Not a file this asks for.");
        picking.Open(Document.Id).ShouldBeFalse(); // it opens as usual

        picking.Select(A, [Document.Id, Photo.Id]);
        Names(picking).ShouldBe(["photo.png"]);
    }

    [Fact]
    public void Unscanned_files_and_files_outside_public_folders_are_refused()
    {
        Picking().Refusal(File("a.png", "image/png", ScanStatus.Infected), true).ShouldBe("Infected: quarantined");
        Picking().Refusal(File("a.png", "image/png", ScanStatus.Pending), true).ShouldBe("Waiting for the virus check");
        Picking(publicOnly: true).Refusal(Photo, false).ShouldBe("Only files in public folders can be chosen here.");
        Picking(publicOnly: true).Refusal(Photo, true).ShouldBeNull();
    }

    [Fact]
    public void Multiple_mode_keeps_what_was_chosen_in_other_folders()
    {
        var picking = Picking(multiple: true);
        Show(picking, A, false, Photo);
        picking.Select(A, [Photo.Id]);

        Show(picking, B, false, Second);
        picking.Select(B, []);
        picking.Select(B, [Second.Id]);
        Names(picking).ShouldBe(["photo.png", "second.jpg"]);

        // Back in the first folder the explorer starts with nothing selected, then gets the chosen ones again.
        var again = picking.ChosenIn(A);
        Show(picking, A, false, Photo);
        picking.Select(A, []);
        picking.Select(A, again);
        Names(picking).Order().ShouldBe(["photo.png", "second.jpg"]);
        picking.Select(A, []); // the user clears the selection there
        Names(picking).ShouldBe(["second.jpg"]);
    }

    [Fact]
    public void A_search_hides_chosen_files_and_a_delete_drops_them()
    {
        var picking = Picking(multiple: true);
        Show(picking, A, false, Photo, Second);
        picking.Select(A, [Photo.Id, Second.Id]);

        Show(picking, A, true, Second);
        picking.Select(A, [Second.Id]);
        Names(picking).ShouldBe(["photo.png", "second.jpg"]);

        Show(picking, A, false, Second); // photo.png was deleted or moved away
        Names(picking).ShouldBe(["second.jpg"]);
    }

    [Fact]
    public void Opening_a_file_that_can_be_chosen_finishes_the_picking()
    {
        var done = 0;
        var single = Picking();
        single.Done = () => done++;
        Show(single, A, false, Photo, Second);
        single.Select(A, [Photo.Id]);
        single.Open(Second.Id).ShouldBeTrue();
        Names(single).ShouldBe(["second.jpg"]);

        var multiple = Picking(multiple: true);
        multiple.Done = () => done++;
        Show(multiple, A, false, Photo, Second);
        multiple.Select(A, [Photo.Id]);
        multiple.Open(Second.Id).ShouldBeTrue();
        Names(multiple).ShouldBe(["photo.png", "second.jpg"]);
        done.ShouldBe(2);
    }

    [Fact]
    public void Accept_is_read_as_a_list_or_as_the_platform_pickers_string()
    {
        static JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
        FilePicking.AcceptList(Json("""["image/*", " .pdf "]""")).ShouldBe(["image/*", ".pdf"]);
        FilePicking.AcceptList(Json("\"image/*,.pdf\"")).ShouldBe(["image/*", ".pdf"]);
        FilePicking.AcceptList(null).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Choose")]
    [InlineData("Select a file and choose it, or double-click it.")]
    [InlineData("Not a file this asks for.")]
    [InlineData("Infected: quarantined")]
    [InlineData("Waiting for the virus check")]
    [InlineData("Withdrawn: it can no longer be used.")]
    [InlineData("Only files in public folders can be chosen here.")]
    public void Texts_are_in_Arabic(string key)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo("ar");
        try
        {
            new EmbeddedJsonStringLocalizerFactory().Create(typeof(Files))[key].Value.ShouldNotBe(key);
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
