using System.Reflection;
using System.Text.Json;
using soft.square.net.Module.Storage.Dialogs;
using soft.square.net.Module.Storage.OpenWith;
using soft.square.net.Module.Storage.Pages;
using soft.square.net.ModularBlazor.Abstractions;
using soft.square.net.Share.All;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>
/// "Open with" in the File Browser: Storage's own handlers, the platform's handlers, the older Explorer extensions adapted,
/// and which of them the explorer offers for a file (its type, its access list, the office editor's extensions).
/// </summary>
public sealed class OpenWithTests
{
    private const int Read = StorageAccess.Read, Write = StorageAccess.Write;
    private static readonly IReadOnlySet<string> Office = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".docx", ".xlsx" };

    private static StorageFile File(string name, string? type, int rights = Read | Write, bool clean = true) =>
        new(Guid.NewGuid(), name, type, false, rights, clean, 1024, 3, Guid.NewGuid());

    private static OpenWithCatalog Own(IReadOnlySet<string>? office = null, params ModuleDialogInfo[] legacy) =>
        new(null, legacy, office ?? Office);

    private static string[] Ids(IEnumerable<OpenWithHandler> handlers) => [.. handlers.Select(h => h.Id)];

    [Fact]
    public void Storage_declares_its_handlers_on_its_own_dialogs()
    {
        var own = OpenWithCatalog.OwnHandlers();
        Ids(own).ShouldBe(["Module.Storage:edit-image", "Module.Storage:focal-point", "Module.Storage:office-view", "Module.Storage:office-edit",
            "Module.Storage:withdraw", "Module.Storage:reinstate"], ignoreOrder: true);

        var edit = own.Single(h => h.Id == "Module.Storage:edit-image");
        edit.Verb.ShouldBe(OpenWithVerbs.Edit);
        edit.Dialog.ShouldBe(StorageFileHandlers.ImageEditorDialog);
        edit.MimeTypes.ShouldBe(["image/jpeg", "image/png", "image/webp"]);
        edit.Permissions.ShouldBe(["storage.access", "storage.admin"]);
        own.Single(h => h.Id == "Module.Storage:focal-point").Verb.ShouldBe(OpenWithVerbs.Describe);
        own.Single(h => h.Id == "Module.Storage:office-view").Extensions!.ShouldContain(".docx");

        // The server keeps a handler only when its dialog is one of the module's [ClientDialog]s.
        var dialogs = typeof(StorageFileHandlers).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<ClientDialogAttribute>()).OfType<ClientDialogAttribute>().ToList();
        foreach (var h in own) dialogs.ShouldContain(d => d.Id == h.Dialog, h.Id);
        dialogs.Where(d => d.Id is StorageFileHandlers.ImageEditorDialog or StorageFileHandlers.OfficeDialog).ShouldAllBe(d => d.Window);
    }

    [Fact]
    public void The_handler_attribute_has_the_platform_contract_name_the_server_reads()
    {
        var attribute = typeof(StorageFileHandlers).Assembly.GetCustomAttributesData()
            .Where(a => a.AttributeType.Name == "FileHandlerAttribute").ToList();
        attribute.Count.ShouldBe(6);
        attribute[0].AttributeType.FullName.ShouldBe("soft.square.net.ModularBlazor.Abstractions.Files.FileHandlerAttribute");
        attribute.ShouldAllBe(a => a.ConstructorArguments.Count == 3);
        // The named arguments the platform's inspector reads.
        var named = attribute.SelectMany(a => a.NamedArguments.Select(n => n.MemberName)).ToHashSet();
        named.ShouldBeSubsetOf(["Verb", "MimeTypes", "Extensions", "Permissions", "Icon", "Priority", "Multiple"]);
    }

    [Fact]
    public void An_image_offers_the_editor_and_the_focal_point_when_the_user_may_write_it()
    {
        var catalog = Own();
        var photo = File("photo.JPG", "image/jpeg");

        Ids(catalog.For(photo)).ShouldBe(["Module.Storage:edit-image", "Module.Storage:focal-point", "Module.Storage:withdraw"]);
        catalog.Default(photo, OpenWithVerbs.Edit)!.Id.ShouldBe("Module.Storage:edit-image");
        catalog.Default(photo).ShouldBeNull(); // no viewer: Open opens a new tab, as before

        var readOnly = File("photo.jpg", "image/jpeg", rights: Read);
        // Both change the image or its renditions; Withdraw… needs storage.withdraw, not the access list.
        Ids(catalog.For(readOnly)).ShouldBe(["Module.Storage:withdraw"]);
        Ids(catalog.For(File("photo.jpg", "image/jpeg", clean: false))).ShouldBe(["Module.Storage:withdraw"]); // not virus-checked yet: only a takedown
        catalog.For(File("photo.jpg", "image/jpeg", rights: 0)).ShouldBeEmpty();
        Ids(catalog.For(File("anim.gif", "image/gif"))).ShouldBe(["Module.Storage:withdraw"]); // any file can be taken down
    }

    [Fact]
    public void A_document_opens_in_the_office_editor_only_for_the_extensions_it_reports()
    {
        var catalog = Own();
        var doc = File("Report.DOCX", "application/vnd.openxmlformats-officedocument.wordprocessingml.document");

        catalog.Default(doc)!.Id.ShouldBe("Module.Storage:office-view");
        catalog.Default(doc, OpenWithVerbs.Edit)!.Id.ShouldBe("Module.Storage:office-edit");
        catalog.Default(File("report.docx", null, rights: Read), OpenWithVerbs.Edit).ShouldBeNull(); // reading only
        catalog.Default(File("report.docx", null, rights: Read))!.Id.ShouldBe("Module.Storage:office-view");

        catalog.Default(File("slides.pptx", null)).ShouldBeNull(); // the editor does not report .pptx
        Own(office: new HashSet<string>()).Default(doc).ShouldBeNull(); // the editor is off
    }

    [Fact]
    public void The_menu_hides_what_Open_and_Edit_already_do_and_what_the_file_does_not_take()
    {
        var catalog = Own();
        var photo = File("photo.png", "image/png");
        var deny = catalog.Deny(photo).ToHashSet();
        // Edit opens the image editor; the focal point is in the same window.
        deny.ShouldContain("open-with:Module.Storage:edit-image");
        deny.ShouldContain("open-with:Module.Storage:focal-point");
        deny.ShouldContain("open-with:Module.Storage:office-view");

        var doc = catalog.Deny(File("a.docx", null)).ToHashSet();
        doc.ShouldContain("open-with:Module.Storage:office-view");  // Open
        doc.ShouldContain("open-with:Module.Storage:office-edit");  // the same editor
        catalog.MenuIds.Count().ShouldBe(6);
    }

    [Fact]
    public void Another_modules_handlers_come_from_the_registry_grouped_by_verb()
    {
        var registry = OpenWithCatalog.OwnHandlers().Append(
            new OpenWithHandler("Module.Media:describe", "Describe…", "Module.Media/describe", OpenWithVerbs.Describe, ["*/*"], Multiple: true,
                Titles: new Dictionary<string, string> { ["ar"] = "وصف…" })).Append(
            new OpenWithHandler("Module.Viewer:view", "Preview", "Module.Viewer/view", OpenWithVerbs.View, ["image/*"], Priority: -5)).ToList();
        var catalog = new OpenWithCatalog(registry, [], Office);
        var photo = File("photo.png", "image/png");

        Ids(catalog.For(photo)).ShouldBe(["Module.Viewer:view", "Module.Storage:edit-image", "Module.Storage:focal-point", "Module.Media:describe", "Module.Storage:withdraw"]);
        catalog.Default(photo)!.Id.ShouldBe("Module.Viewer:view");
        var deny = catalog.Deny(photo).ToHashSet();
        deny.ShouldNotContain("open-with:Module.Media:describe");
        deny.ShouldContain("open-with:Module.Viewer:view"); // Open does it

        // Several files: only handlers that take several, and that take every one of them.
        var files = new[] { photo, File("notes.pdf", "application/pdf") };
        Ids(catalog.For(files)).ShouldBe(["Module.Media:describe"]);
        catalog.For(new[] { photo, File("b.pdf", "application/pdf", rights: 0) }).ShouldBeEmpty();
        catalog.For(Array.Empty<StorageFile>()).ShouldBeEmpty();
    }

    [Fact]
    public void Older_explorer_extensions_are_adapted_and_shown_once()
    {
        var describe = new ModuleDialogInfo("Module.Media/describe", "Describe…");
        var tag = new ModuleDialogInfo("Module.Tags/tag", "Tag");
        var catalog = Own(null, describe, tag);

        var adapted = catalog.Handlers.Single(h => h.Dialog == "Module.Tags/tag");
        adapted.Legacy.ShouldBeTrue();
        adapted.Verb.ShouldBe(OpenWithVerbs.Describe);
        adapted.Multiple.ShouldBeTrue();
        adapted.Id.ShouldBe("Module.Tags:Module.Tags/tag");
        catalog.For(File("any.bin", null)).Select(h => h.Dialog).ShouldBe(["Module.Media/describe", "Module.Tags/tag"]);

        // A module that declares a handler on the same dialog: the handler is kept, not both.
        var registry = OpenWithCatalog.OwnHandlers().Append(
            new OpenWithHandler("Module.Media:describe", "Describe…", "Module.Media/describe", OpenWithVerbs.Describe, ["*/*"], Multiple: true)).ToList();
        var both = new OpenWithCatalog(registry, [describe], Office);
        both.Handlers.Where(h => h.Dialog == "Module.Media/describe").ShouldHaveSingleItem().Legacy.ShouldBeFalse();
    }

    [Fact]
    public void After_an_upload_the_banner_offers_a_describe_handler_that_takes_all_the_files()
    {
        var uploaded = new[] { File("a.jpg", "image/jpeg", clean: false), File("b.pdf", "application/pdf", clean: false) };
        var legacy = new ModuleDialogInfo("Module.Old/after-upload", "Describe");

        Own().AfterUpload(uploaded, []).ShouldBeNull();
        Own().AfterUpload(uploaded, [legacy])!.Dialog.ShouldBe("Module.Old/after-upload");
        Own().AfterUpload([], [legacy]).ShouldBeNull();
        // Nor for one file: "Withdraw…" takes any file and is a Describe handler, but an upload is never offered a takedown.
        Own().AfterUpload([File("a.jpg", "image/jpeg")], []).ShouldBeNull();
        Own().AfterUpload([File("a.jpg", "image/jpeg")], [legacy])!.Dialog.ShouldBe("Module.Old/after-upload");

        var registry = OpenWithCatalog.OwnHandlers().Append(
            new OpenWithHandler("Module.Media:describe", "Describe…", "Module.Media/describe", OpenWithVerbs.Describe, ["*/*"], Multiple: true)).ToList();
        // Describe is offered while the virus check runs (it writes what is known about the files, not their bytes);
        // the focal point (Storage's, renditions) is not offered after an upload.
        new OpenWithCatalog(registry, [], Office).AfterUpload(uploaded, [legacy])!.Id.ShouldBe("Module.Media:describe");
        new OpenWithCatalog(registry, [], Office).AfterUpload([File("a.jpg", "image/jpeg")], [])!.Id.ShouldBe("Module.Media:describe");
    }

    [Fact]
    public void The_office_editor_edits_no_more_than_it_shows_and_leaves_pdf_and_keys_alone()
    {
        static HashSet<string> Extensions(string id) => typeof(StorageFileHandlers).Assembly.GetCustomAttributesData()
            .Where(a => a.AttributeType.Name == "FileHandlerAttribute" && (string?)a.ConstructorArguments[0].Value == id)
            .SelectMany(a => (IEnumerable<System.Reflection.CustomAttributeTypedArgument>)a.NamedArguments.Single(n => n.MemberName == "Extensions").TypedValue.Value!)
            .Select(v => (string)v.Value!).ToHashSet();

        var view = Extensions(StorageFileHandlers.OfficeView);
        var edit = Extensions(StorageFileHandlers.OfficeEdit);
        edit.ShouldBeSubsetOf(view);
        foreach (var type in new[] { ".docx", ".xlsx", ".pptx", ".doc", ".xls", ".ppt", ".odt", ".ods", ".odp", ".csv", ".tsv", ".pptm", ".xlsb" })
            edit.ShouldContain(type);
        foreach (var type in new[] { ".vsdx", ".wpd", ".pages", ".numbers" })
        {
            view.ShouldContain(type);
            edit.ShouldNotContain(type);
        }
        view.ShouldNotContain(".pdf");
        view.ShouldNotContain(".key");
    }

    [Fact]
    public void The_registry_is_read_by_name_through_JSON()
    {
        var platform = new PlatformHandler("Module.Media:describe", "Describe", "Module.Media/describe", "describe", ["image/*"], [".heic"],
            ["media.access"], "scan-eye", 7, new Dictionary<string, string> { ["ar"] = "وصف" }, true);
        var read = HostFileHandlers.Read(platform)!;
        read.Id.ShouldBe("Module.Media:describe");
        read.Extensions.ShouldBe([".heic"]);
        read.Multiple.ShouldBeTrue();
        read.Priority.ShouldBe(7);
        read.Titles!["ar"].ShouldBe("وصف");
        read.Legacy.ShouldBeFalse();

        var registry = new FakeRegistry([platform]);
        HostFileHandlers.All(registry, typeof(FakeRegistry).GetMethod("All"))!.Single().Dialog.ShouldBe("Module.Media/describe");
        HostFileHandlers.All(registry, null).ShouldBeNull(); // a registry without All: the File Browser falls back
        // This test process has the older platform package: no registry to find, so the File Browser uses its own handlers.
        HostFileHandlers.All(new EmptyServices()).ShouldBeNull();
    }

    [Fact]
    public void A_handler_opens_with_the_platforms_parameters()
    {
        var file = File("photo.png", "image/png");
        var json = DialogResult.ToJson(new OpenWithParameters(file.ToRef(), OpenWithVerbs.Edit))!.Value;
        json.GetProperty("verb").GetString().ShouldBe("edit");
        var f = json.GetProperty("file");
        f.GetProperty("id").GetString().ShouldBe(file.Id.ToString());
        f.GetProperty("name").GetString().ShouldBe("photo.png");
        f.GetProperty("mimeType").GetString().ShouldBe("image/png");
        f.GetProperty("size").GetInt64().ShouldBe(1024);
        f.GetProperty("version").GetString().ShouldBe("3");
        f.GetProperty("source").GetString().ShouldBe("storage");

        var several = new OpenWithParameters(file.ToRef(), OpenWithVerbs.Describe, [file.ToRef(), File("b.png", "image/png").ToRef()]);
        var back = DialogResult.ToJson(several)!.Value.Deserialize<OpenWithParameters>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        back.All.Count.ShouldBe(2);
        new OpenWithParameters(file.ToRef(), OpenWithVerbs.Edit).All.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("scan-eye", null, "scanEye")]
    [InlineData("image", null, "image")]
    [InlineData(null, "edit", "edit")]
    [InlineData(null, "describe", "tag")]
    [InlineData("", "view", "eye")]
    public void Menu_icons_are_MudTails_names(string? icon, string? verb, string expected)
    {
        Files.MenuIcon(new OpenWithHandler("m:h", "H", "m/h", verb ?? OpenWithVerbs.View, Icon: icon)).ShouldBe(expected);
    }

    [Fact]
    public void Image_editor_types_are_the_ones_the_edit_handler_declares()
    {
        var edit = OpenWithCatalog.OwnHandlers().Single(h => h.Id == StorageFileHandlers.Id(StorageFileHandlers.EditImage));
        ImageEditorDialog.EditableTypes.Keys.ShouldBe(edit.MimeTypes!, ignoreOrder: true);
    }

    /// <summary>The platform's FileHandlerInfo shape (Share.All, preview.21+).</summary>
    private sealed record PlatformHandler(string Id, string Title, string Dialog, string Verb, IReadOnlyList<string>? MimeTypes,
        IReadOnlyList<string>? Extensions, IReadOnlyList<string>? Permissions, string? Icon, int Priority,
        IReadOnlyDictionary<string, string>? Titles, bool Multiple)
    {
        [System.Text.Json.Serialization.JsonIgnore] public string ModuleId => Id.Split(':')[0];
    }

    private sealed class FakeRegistry(IReadOnlyList<PlatformHandler> handlers)
    {
        public IReadOnlyList<PlatformHandler> All(string? verb = null) => handlers;
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    [Fact]
    public void Withdraw_is_offered_on_served_files_and_reinstate_on_withdrawn_ones()
    {
        var catalog = Own();
        var served = File("lead.jpg", "image/jpeg");
        var withdrawn = File("old.jpg", "image/jpeg", clean: false) with { Withdrawn = "legal" };

        var forServed = Ids(catalog.For(served));
        forServed.ShouldContain("Module.Storage:withdraw");
        forServed.ShouldNotContain("Module.Storage:reinstate");

        // A withdrawn file's bytes are not handed out: no View or Edit handler, only Reinstate (and other Describe ones).
        var forWithdrawn = Ids(catalog.For(withdrawn));
        forWithdrawn.ShouldContain("Module.Storage:reinstate");
        forWithdrawn.ShouldNotContain("Module.Storage:withdraw");
        forWithdrawn.ShouldNotContain("Module.Storage:edit-image");
        forWithdrawn.ShouldNotContain("Module.Storage:focal-point");
        catalog.Handlers.Single(h => h.Id == "Module.Storage:withdraw").Permissions.ShouldBe(["storage.withdraw", "storage.admin"]);
    }
}
