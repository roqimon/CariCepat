using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using QuickFind.ApplicationCore.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace QuickFind.SearchProviders.Documents;

/// <summary>One extractor for live search, indexing and Finder. No snippet truncation.</summary>
public static class DocumentTextExtractor
{
    public const int Version = 2;
    public const long MaxFileSizeBytes = 25L * 1024 * 1024;
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".doc", ".docx", ".xlsx", ".xlsm", ".pptx", ".txt", ".md", ".csv", ".log", ".json", ".xml", ".ini", ".yaml", ".yml" };

    public static DocumentContent Extract(string path, CancellationToken token = default, bool includeCoordinates = false)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileSizeBytes) throw new IOException("Dokumen melebihi batas 25 MiB; belum diindeks.");
        token.ThrowIfCancellationRequested();
        string ext = info.Extension.ToLowerInvariant();
        var content = new DocumentContent { ExtractorVersion = Version };
        if (ext == ".pdf")
        {
            using var doc = PdfDocument.Open(path);
            foreach (var page in doc.GetPages())
            {
                token.ThrowIfCancellationRequested();
                var section = new DocumentSection { Location = $"PDF Hal. {page.Number}", PageNumber = page.Number,
                    Text = ContentOrderTextExtractor.GetText(page) };
                if (includeCoordinates)
                {
                    int cursor = 0;
                    foreach (var letter in page.Letters)
                    {
                        if (string.IsNullOrWhiteSpace(letter.Value)) continue;
                        int at = -1;
                        foreach (char ch in letter.Value)
                        {
                            if (char.IsWhiteSpace(ch)) continue;
                            while (cursor < section.Text.Length && char.IsWhiteSpace(section.Text[cursor])) cursor++;
                            if (cursor >= section.Text.Length || section.Text[cursor] != ch)
                                throw new InvalidDataException($"Pemetaan glyph gagal pada halaman {page.Number}.");
                            if (at < 0) at = cursor;
                            cursor++;
                        }
                        if (at < 0) continue;
                        var box = letter.GlyphRectangle;
                        section.Glyphs.Add(new DocumentGlyph { Start = at, Length = cursor - at,
                            X = box.BottomLeft.X, Y = box.BottomLeft.Y, Width = box.Width, Height = box.Height });
                    }
                }
                content.Sections.Add(section);
            }
        }
        else if (ext == ".doc")
            Add(content, "Word", QuickFind.ApplicationCore.LegacyWordDocExtractor.ExtractText(path, int.MaxValue) ?? "");
        else if (ext is ".docx" or ".xlsx" or ".xlsm" or ".pptx")
        {
            using var zip = ZipFile.OpenRead(path);
            if (ext == ".docx") ExtractWord(zip, content, token);
            else if (ext == ".pptx") ExtractPresentation(zip, content, token);
            else ExtractWorkbook(zip, content, token);
        }
        else if (SupportedExtensions.Contains(ext)) Add(content, "Teks", File.ReadAllText(path));
        else throw new NotSupportedException($"Ekstraksi isi {ext} belum didukung.");
        token.ThrowIfCancellationRequested();
        return content;
    }

    private static void Add(DocumentContent content, string location, string text) =>
        content.Sections.Add(new DocumentSection { Location = location, Text = text });

    private static XDocument? Read(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        if (entry == null) return null;
        using var stream = entry.Open();
        using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit, MaxCharactersInDocument = 64L * 1024 * 1024 });
        return XDocument.Load(reader);
    }

    private static string Resolve(string source, string target) =>
        new Uri(new Uri("https://package/" + source), target).AbsolutePath.TrimStart('/');

    private static Dictionary<string, string> Relationships(ZipArchive zip, string source)
    {
        string folder = source[..(source.LastIndexOf('/') + 1)];
        string file = source[(source.LastIndexOf('/') + 1)..];
        var rels = Read(zip, folder + "_rels/" + file + ".rels");
        return rels?.Root?.Elements().Where(e => (string?)e.Attribute("TargetMode") != "External")
            .Where(e => e.Attribute("Id") != null && e.Attribute("Target") != null)
            .ToDictionary(e => (string)e.Attribute("Id")!, e => Resolve(source, (string)e.Attribute("Target")!)) ?? new();
    }

    private static void ExtractWord(ZipArchive zip, DocumentContent result, CancellationToken token)
    {
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var entries = zip.Entries.Where(e => e.FullName == "word/document.xml" ||
            (e.FullName.StartsWith("word/", StringComparison.Ordinal) &&
            (Path.GetFileName(e.FullName).StartsWith("header") || Path.GetFileName(e.FullName).StartsWith("footer") ||
             e.FullName is "word/footnotes.xml" or "word/endnotes.xml") && e.FullName.EndsWith(".xml")))
            .OrderBy(e => e.FullName == "word/document.xml" ? 0 : 1).ThenBy(e => e.FullName);
        foreach (var entry in entries)
        {
            var xml = Read(zip, entry.FullName)!;
            int paragraph = 0;
            foreach (var p in xml.Descendants(w + "p"))
            {
                token.ThrowIfCancellationRequested();
                var sb = new StringBuilder();
                foreach (var node in p.Descendants().Where(n => n.Ancestors(w + "p").FirstOrDefault() == p))
                {
                    if (node.Name == w + "t") sb.Append(node.Value);
                    else if (node.Name == w + "tab") sb.Append('\t');
                    else if (node.Name == w + "br" || node.Name == w + "cr") sb.AppendLine();
                }
                Add(result, $"Word {Path.GetFileName(entry.FullName)} ¶{++paragraph}", sb.ToString());
            }
        }
    }

    private static void ExtractWorkbook(ZipArchive zip, DocumentContent result, CancellationToken token)
    {
        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var shared = Read(zip, "xl/sharedStrings.xml")?.Descendants(s + "si")
            .Select(si => string.Concat(si.Descendants(s + "t").Select(t => t.Value))).ToArray() ?? Array.Empty<string>();
        var workbook = Read(zip, "xl/workbook.xml") ?? throw new InvalidDataException("Workbook XML tidak ditemukan.");
        var rels = Relationships(zip, "xl/workbook.xml");
        foreach (var sheet in workbook.Descendants(s + "sheet"))
        {
            token.ThrowIfCancellationRequested();
            if (!rels.TryGetValue((string?)sheet.Attribute(r + "id") ?? "", out string? path))
                throw new InvalidDataException("Relasi worksheet tidak ditemukan.");
            var xml = Read(zip, path) ?? throw new InvalidDataException("Worksheet tidak ditemukan.");
            foreach (var cell in xml.Descendants(s + "c"))
            {
                token.ThrowIfCancellationRequested();
                string type = (string?)cell.Attribute("t") ?? "";
                string value = cell.Element(s + "v")?.Value ?? "";
                if (type == "s")
                {
                    if (!int.TryParse(value, out int index) || index < 0 || index >= shared.Length)
                        throw new InvalidDataException("Indeks shared string tidak valid.");
                    value = shared[index];
                }
                else if (type == "inlineStr") value = string.Concat(cell.Descendants(s + "t").Select(t => t.Value));
                else if (type == "b") value = value == "1" ? "TRUE" : "FALSE";
                Add(result, $"Sheet {(string?)sheet.Attribute("name")}!{(string?)cell.Attribute("r")}", value);
            }
        }
    }

    private static void ExtractPresentation(ZipArchive zip, DocumentContent result, CancellationToken token)
    {
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var presentation = Read(zip, "ppt/presentation.xml") ?? throw new InvalidDataException("Presentation XML tidak ditemukan.");
        var rels = Relationships(zip, "ppt/presentation.xml");
        int ordinal = 0;
        foreach (var id in presentation.Descendants(p + "sldId"))
        {
            token.ThrowIfCancellationRequested();
            if (!rels.TryGetValue((string?)id.Attribute(r + "id") ?? "", out string? path))
                throw new InvalidDataException("Relasi slide tidak ditemukan.");
            var slide = Read(zip, path) ?? throw new InvalidDataException("Slide tidak ditemukan.");
            var text = string.Join(Environment.NewLine, slide.Descendants(a + "p")
                .Select(paragraph => string.Concat(paragraph.Descendants()
                    .Where(n => n.Name == a + "t" || n.Name == a + "br")
                    .Select(n => n.Name == a + "br" ? "\n" : n.Value))));
            Add(result, $"Slide {++ordinal}", text);
        }
    }
}
