using System.IO.Compression;
using System.Xml.Linq;
using soft.square.net.Module.Storage.Documents;
using soft.square.net.Module.Storage.Pages;

namespace soft.square.net.Module.Storage.Tests;

/// <summary>
/// The blank documents of the explorer's "New" menu: each is a readable Office Open XML package whose parts are all
/// typed and all point at parts that exist, right to left when the language is.
/// </summary>
public sealed class NewDocumentTests
{
    private static Dictionary<string, XDocument> Parts(string extension, bool rightToLeft)
    {
        using var zip = new ZipArchive(new MemoryStream(BlankDocuments.Create(extension, rightToLeft)), ZipArchiveMode.Read);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            return XDocument.Load(stream); // throws when a part is not well-formed
        });
    }

    [Theory]
    [InlineData(".docx", "word/document.xml")]
    [InlineData(".xlsx", "xl/workbook.xml")]
    [InlineData(".pptx", "ppt/presentation.xml")]
    public void Every_part_is_typed_and_every_relationship_has_its_target(string extension, string main)
    {
        var parts = Parts(extension, rightToLeft: false);
        parts.Keys.ShouldContain(main);

        var typed = parts["[Content_Types].xml"].Root!.Elements().Attributes("PartName").Select(a => a.Value.TrimStart('/')).ToList();
        typed.ShouldBeSubsetOf(parts.Keys);
        parts.Keys.Where(k => k != "[Content_Types].xml" && !k.EndsWith(".rels")).ShouldBeSubsetOf(typed);

        foreach (var (name, rels) in parts.Where(p => p.Key.EndsWith(".rels")))
        {
            // "a/_rels/b.xml.rels" describes "a/b.xml": its targets are relative to "a/".
            var folder = new Uri(new Uri("zip:///"), name.Replace("_rels/", ""));
            foreach (var target in rels.Root!.Elements().Attributes("Target"))
                parts.Keys.ShouldContain(new Uri(folder, target.Value).AbsolutePath.TrimStart('/'), name);
        }
    }

    [Theory]
    [InlineData(".docx", "word/document.xml", "<w:bidi")]
    [InlineData(".xlsx", "xl/worksheets/sheet1.xml", "rightToLeft=\"1\"")]
    [InlineData(".pptx", "ppt/presentation.xml", "rtl=\"1\"")]
    public void A_right_to_left_language_gets_a_right_to_left_document(string extension, string part, string mark)
    {
        Parts(extension, rightToLeft: true)[part].ToString().ShouldContain(mark);
        Parts(extension, rightToLeft: false)[part].ToString().ShouldNotContain(mark);
    }

    [Fact]
    public void The_menu_ids_are_the_kinds() => BlankDocuments.MenuIds.ShouldBe(BlankDocuments.Kinds.Select(k => k.MenuId));

    [Theory]
    [InlineData("Report", "Report.docx")]
    [InlineData("Report.DOCX", "Report.DOCX")]
    [InlineData("Plan 2026.v2", "Plan 2026.v2.docx")]
    public void The_extension_is_added_when_missing(string name, string expected) => Files.WithExtension(name, ".docx").ShouldBe(expected);
}
