using System.IO.Compression;
using System.Text;

namespace soft.square.net.Module.Storage.Documents;

/// <summary>One kind of blank document the explorer's "New" menu offers.</summary>
/// <param name="MenuId">The explorer's command id; also the id its deny lists name to hide the entry.</param>
/// <param name="Title">The menu entry, in English (i18n key).</param>
/// <param name="DefaultName">The name the prompt proposes, in English (i18n key), without the extension.</param>
internal sealed record NewDocumentKind(string MenuId, string Extension, string Title, string DefaultName, string ContentType);

/// <summary>
/// Empty Word, Excel and PowerPoint files (Office Open XML), built here so no binary template has to be shipped. A
/// right-to-left language gets a right-to-left document: paragraphs, the sheet, and the slide's text.
/// </summary>
internal static class BlankDocuments
{
    public static readonly IReadOnlyList<NewDocumentKind> Kinds =
    [
        new("new-docx", ".docx", "Word document", "New document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        new("new-xlsx", ".xlsx", "Excel workbook", "New spreadsheet", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        new("new-pptx", ".pptx", "PowerPoint presentation", "New presentation", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
    ];

    public static readonly string[] MenuIds = ["new-docx", "new-xlsx", "new-pptx"];

    public static byte[] Create(string extension, bool rightToLeft) => extension switch
    {
        ".docx" => Package(Word(rightToLeft)),
        ".xlsx" => Package(Excel(rightToLeft)),
        ".pptx" => Package(PowerPoint(rightToLeft)),
        _ => throw new ArgumentOutOfRangeException(nameof(extension), extension, "No blank document of this kind."),
    };

    private const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";
    private const string Office = "application/vnd.openxmlformats-officedocument.";
    private const string Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Presentation = "http://schemas.openxmlformats.org/presentationml/2006/main";

    private static string ContentTypes(params (string Part, string Type)[] parts) =>
        Xml + "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">"
        + "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>"
        + "<Default Extension=\"xml\" ContentType=\"application/xml\"/>"
        + string.Concat(parts.Select(p => $"<Override PartName=\"/{p.Part}\" ContentType=\"{Office}{p.Type}+xml\"/>"))
        + "</Types>";

    private static string Rels(params (string Type, string Target)[] targets) =>
        Xml + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
        + string.Concat(targets.Select((t, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{Relationships}/{t.Type}\" Target=\"{t.Target}\"/>"))
        + "</Relationships>";

    private static (string, string)[] Word(bool rtl)
    {
        const string w = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
        var paragraph = rtl ? "<w:bidi/>" : "";
        var run = rtl ? "<w:rtl/>" : "";
        return
        [
            ("[Content_Types].xml", ContentTypes(
                ("word/document.xml", "wordprocessingml.document.main"), ("word/styles.xml", "wordprocessingml.styles"))),
            ("_rels/.rels", Rels(("officeDocument", "word/document.xml"))),
            ("word/_rels/document.xml.rels", Rels(("styles", "styles.xml"))),
            ("word/styles.xml", $"{Xml}<w:styles {w}><w:docDefaults><w:rPrDefault><w:rPr>{run}<w:sz w:val=\"22\"/><w:szCs w:val=\"22\"/></w:rPr></w:rPrDefault>"
                + $"<w:pPrDefault><w:pPr>{paragraph}</w:pPr></w:pPrDefault></w:docDefaults>"
                + "<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/></w:style></w:styles>"),
            ("word/document.xml", $"{Xml}<w:document {w}><w:body><w:p/><w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/>"
                + "<w:pgMar w:top=\"1440\" w:right=\"1440\" w:bottom=\"1440\" w:left=\"1440\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/>"
                + $"{paragraph}</w:sectPr></w:body></w:document>"),
        ];
    }

    private static (string, string)[] Excel(bool rtl)
    {
        const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        var view = rtl ? " rightToLeft=\"1\"" : "";
        return
        [
            ("[Content_Types].xml", ContentTypes(
                ("xl/workbook.xml", "spreadsheetml.sheet.main"), ("xl/worksheets/sheet1.xml", "spreadsheetml.worksheet"))),
            ("_rels/.rels", Rels(("officeDocument", "xl/workbook.xml"))),
            ("xl/_rels/workbook.xml.rels", Rels(("worksheet", "worksheets/sheet1.xml"))),
            ("xl/workbook.xml", $"{Xml}<workbook {main} xmlns:r=\"{Relationships}\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/worksheets/sheet1.xml", $"{Xml}<worksheet {main}><sheetViews><sheetView workbookViewId=\"0\"{view}/></sheetViews><sheetData/></worksheet>"),
        ];
    }

    private static (string, string)[] PowerPoint(bool rtl)
    {
        var ns = $"xmlns:a=\"{Drawing}\" xmlns:r=\"{Relationships}\" xmlns:p=\"{Presentation}\"";
        // An empty shape tree: the slide, its layout and its master have no placeholders.
        const string tree = "<p:cSld><p:spTree><p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/></p:spTree></p:cSld>";
        var level = rtl ? "<a:lvl1pPr algn=\"r\" rtl=\"1\"/>" : "<a:lvl1pPr algn=\"l\" rtl=\"0\"/>";
        return
        [
            ("[Content_Types].xml", ContentTypes(
                ("ppt/presentation.xml", "presentationml.presentation.main"),
                ("ppt/slideMasters/slideMaster1.xml", "presentationml.slideMaster"),
                ("ppt/slideLayouts/slideLayout1.xml", "presentationml.slideLayout"),
                ("ppt/slides/slide1.xml", "presentationml.slide"),
                ("ppt/theme/theme1.xml", "theme"))),
            ("_rels/.rels", Rels(("officeDocument", "ppt/presentation.xml"))),
            ("ppt/_rels/presentation.xml.rels", Rels(
                ("slideMaster", "slideMasters/slideMaster1.xml"), ("slide", "slides/slide1.xml"), ("theme", "theme/theme1.xml"))),
            ("ppt/presentation.xml", $"{Xml}<p:presentation {ns}{(rtl ? " rtl=\"1\"" : "")}>"
                + "<p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>"
                + "<p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/></p:sldIdLst>"
                + "<p:sldSz cx=\"12192000\" cy=\"6858000\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/>"
                + $"<p:defaultTextStyle>{level}</p:defaultTextStyle></p:presentation>"),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Rels(("slideLayout", "../slideLayouts/slideLayout1.xml"), ("theme", "../theme/theme1.xml"))),
            ("ppt/slideMasters/slideMaster1.xml", $"{Xml}<p:sldMaster {ns}>{tree}"
                + "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\""
                + " accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>"
                + "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst>"
                + $"<p:txStyles><p:titleStyle>{level}</p:titleStyle><p:bodyStyle>{level}</p:bodyStyle><p:otherStyle>{level}</p:otherStyle></p:txStyles></p:sldMaster>"),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Rels(("slideMaster", "../slideMasters/slideMaster1.xml"))),
            ("ppt/slideLayouts/slideLayout1.xml", $"{Xml}<p:sldLayout {ns} type=\"blank\">{tree}</p:sldLayout>"),
            ("ppt/slides/_rels/slide1.xml.rels", Rels(("slideLayout", "../slideLayouts/slideLayout1.xml"))),
            ("ppt/slides/slide1.xml", $"{Xml}<p:sld {ns}>{tree}</p:sld>"),
            ("ppt/theme/theme1.xml", Theme),
        ];
    }

    private static readonly string Theme = BuildTheme();

    /// <summary>The smallest theme the schema allows: twelve colours, two fonts and three of each style.</summary>
    private static string BuildTheme()
    {
        static string Colour(string name, string rgb) => $"<a:{name}><a:srgbClr val=\"{rgb}\"/></a:{name}>";
        const string font = "<a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"Arial\"/>";
        const string fill = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>";
        const string line = "<a:ln w=\"6350\">" + fill + "</a:ln>";
        const string effect = "<a:effectStyle><a:effectLst/></a:effectStyle>";
        return Xml + $"<a:theme xmlns:a=\"{Drawing}\" name=\"Office\"><a:themeElements><a:clrScheme name=\"Office\">"
            + Colour("dk1", "000000") + Colour("lt1", "FFFFFF") + Colour("dk2", "44546A") + Colour("lt2", "E7E6E6")
            + Colour("accent1", "4472C4") + Colour("accent2", "ED7D31") + Colour("accent3", "A5A5A5") + Colour("accent4", "FFC000")
            + Colour("accent5", "5B9BD5") + Colour("accent6", "70AD47") + Colour("hlink", "0563C1") + Colour("folHlink", "954F72")
            + $"</a:clrScheme><a:fontScheme name=\"Office\"><a:majorFont>{font}</a:majorFont><a:minorFont>{font}</a:minorFont></a:fontScheme>"
            + $"<a:fmtScheme name=\"Office\"><a:fillStyleLst>{fill}{fill}{fill}</a:fillStyleLst><a:lnStyleLst>{line}{line}{line}</a:lnStyleLst>"
            + $"<a:effectStyleLst>{effect}{effect}{effect}</a:effectStyleLst><a:bgFillStyleLst>{fill}{fill}{fill}</a:bgFillStyleLst></a:fmtScheme>"
            + "</a:themeElements></a:theme>";
    }

    private static byte[] Package((string Name, string Text)[] parts)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in parts)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }
}
