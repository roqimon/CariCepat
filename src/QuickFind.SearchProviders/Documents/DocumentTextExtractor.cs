using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ExcelDataReader;
using QuickFind.ApplicationCore.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace QuickFind.SearchProviders.Documents;

/// <summary>One extractor for live search, indexing and Finder. No snippet truncation.</summary>
public static class DocumentTextExtractor
{
    public const int Version = 3;
    public const long MaxFileSizeBytes = 25L * 1024 * 1024;
    private const int MaxZipEntriesToInspect = 200;
    private const long MaxZipEntryUncompressedBytes = 10L * 1024 * 1024;

    static DocumentTextExtractor()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static bool EnableOcrExtraction { get; set; }
    public static Func<string, CancellationToken, string?>? OptionalImageOcrExtractor { get; set; }
    public static Func<string, int, CancellationToken, string?>? OptionalPdfPageOcrExtractor { get; set; }

    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".doc", ".docx", ".xlsx", ".xlsm", ".xls", ".xlsb", ".pptx",
        ".odt", ".ods", ".odp", ".eml", ".zip",
        ".txt", ".md", ".csv", ".log", ".json", ".xml", ".ini", ".yaml", ".yml"
    };

    public static readonly IReadOnlySet<string> OcrImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff"
    };

    /// <summary>
    /// Teks polos di luar daftar dokumen resmi: source code, konfigurasi, skrip,
    /// markup. Semua ini ikut dicari saat "Cek isi" aktif tanpa perlu konversi.
    /// </summary>
    public static readonly IReadOnlySet<string> TextLikeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csx", ".vb", ".fs", ".java", ".kt", ".kts", ".scala", ".groovy",
        ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp", ".hxx", ".m", ".mm", ".swift",
        ".go", ".rs", ".py", ".pyw", ".rb", ".php", ".pl", ".pm", ".lua", ".r", ".jl",
        ".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".vue", ".svelte", ".dart",
        ".html", ".htm", ".xhtml", ".css", ".scss", ".sass", ".less", ".styl",
        ".sql", ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".sh", ".bash", ".zsh",
        ".reg", ".inf", ".manifest", ".config", ".conf", ".cfg", ".properties",
        ".toml", ".gradle", ".sln", ".csproj", ".vbproj", ".props", ".targets", ".nuspec",
        ".rtf", ".tex", ".bib", ".rst", ".adoc", ".diff", ".patch", ".asm", ".srt", ".vtt",
        ".env", ".gitignore", ".dockerfile", ".make", ".mk", ".rsp", ".http", ".rest"
    };

    /// <summary>Format biner yang tidak pernah dibaca sebagai teks.</summary>
    private static readonly IReadOnlySet<string> BinaryExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".msi", ".pdb", ".lib", ".obj", ".bin", ".dat", ".db", ".sqlite",
        ".zip", ".rar", ".7z", ".gz", ".tar", ".iso", ".cab", ".msix", ".appx", ".nupkg",
        ".mp3", ".wav", ".flac", ".ogg", ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm",
        ".ttf", ".otf", ".woff", ".woff2", ".eot", ".ico", ".icns", ".psd", ".ai", ".eps",
        ".class", ".jar", ".pyc", ".pyd", ".so", ".dylib", ".wasm", ".map",
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".gif", ".webp", ".heic", ".raw",
        ".doc", ".docx", ".xls", ".xlsx", ".xlsm", ".xlsb", ".ppt", ".pptx", ".pdf",
        ".odt", ".ods", ".odp", ".eml", ".msg", ".lnk", ".pf", ".etl", ".dmp", ".lock"
    };

    /// <summary>
    /// Menerima ekstensi (".cs") maupun path penuh. Path dipakai untuk menebak
    /// file tanpa ekstensi atau ekstensi tak dikenal lewat isi awalnya.
    /// </summary>
    public static bool IsSupportedForContentSearch(string extensionOrPath)
    {
        if (string.IsNullOrWhiteSpace(extensionOrPath)) return false;
        bool looksLikePath = extensionOrPath.Contains(Path.DirectorySeparatorChar)
                             || extensionOrPath.Contains(Path.AltDirectorySeparatorChar)
                             || extensionOrPath.IndexOf(':') > 0;
        string ext = looksLikePath || !extensionOrPath.StartsWith('.')
            ? Path.GetExtension(extensionOrPath).ToLowerInvariant()
            : extensionOrPath.ToLowerInvariant();

        if (SupportedExtensions.Contains(ext)) return true;
        if (EnableOcrExtraction && OcrImageExtensions.Contains(ext)) return true;
        if (TextLikeExtensions.Contains(ext)) return true;
        if (BinaryExtensions.Contains(ext)) return false;
        // Ekstensi asing / tanpa ekstensi: putuskan dari beberapa kilobyte pertama.
        return looksLikePath && File.Exists(extensionOrPath) && LooksLikeText(extensionOrPath);
    }

    /// <summary>Teks jika tidak ada byte NUL dan mayoritas karakter dapat dicetak.</summary>
    public static bool LooksLikeText(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[8192];
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) return false;
            int printable = 0;
            for (int i = 0; i < read; i++)
            {
                byte b = buffer[i];
                if (b == 0) return false;
                if (b == 9 || b == 10 || b == 13 || (b >= 32 && b < 127) || b >= 160) printable++;
            }
            // UTF-8/ANSI teks normal selalu jauh di atas 90% karakter tercetak.
            return printable >= read * 0.9;
        }
        catch
        {
            return false;
        }
    }

    public static DocumentContent Extract(string path, CancellationToken token = default, bool includeCoordinates = false)
    {
        var info = new FileInfo(path);
        if (info.Length > MaxFileSizeBytes) throw new IOException("Dokumen melebihi batas 25 MiB; belum diindeks.");
        token.ThrowIfCancellationRequested();
        string ext = info.Extension.ToLowerInvariant();
        var content = new DocumentContent { ExtractorVersion = Version };

        if (ext == ".pdf")
        {
            ExtractPdf(path, content, token, includeCoordinates);
        }
        else if (ext == ".doc")
        {
            Add(content, "Word", QuickFind.ApplicationCore.LegacyWordDocExtractor.ExtractText(path, int.MaxValue) ?? "");
        }
        else if (ext is ".docx" or ".xlsx" or ".xlsm" or ".pptx")
        {
            using var zip = ZipFile.OpenRead(path);
            if (ext == ".docx") ExtractWord(zip, content, token);
            else if (ext == ".pptx") ExtractPresentation(zip, content, token);
            else ExtractWorkbook(zip, content, token);
        }
        else if (ext is ".xls" or ".xlsb")
        {
            ExtractLegacyOrBinaryExcel(path, content, token);
        }
        else if (ext is ".odt" or ".ods" or ".odp")
        {
            using var zip = ZipFile.OpenRead(path);
            ExtractOpenDocument(zip, ext, content, token);
        }
        else if (ext == ".eml")
        {
            ExtractEmail(path, content, token);
        }
        else if (ext == ".zip")
        {
            ExtractZipArchive(path, content, token);
        }
        else if (EnableOcrExtraction && OcrImageExtensions.Contains(ext))
        {
            string? ocrText = OptionalImageOcrExtractor?.Invoke(path, token);
            Add(content, "OCR Gambar", ocrText ?? string.Empty);
        }
        else if (SupportedExtensions.Contains(ext) || TextLikeExtensions.Contains(ext))
        {
            Add(content, "Teks", ReadTextFile(path));
        }
        else if (!BinaryExtensions.Contains(ext) && LooksLikeText(path))
        {
            // Ekstensi asing atau tanpa ekstensi tapi isinya jelas teks.
            Add(content, "Teks", ReadTextFile(path));
        }
        else
        {
            throw new NotSupportedException($"Ekstraksi isi {ext} belum didukung.");
        }

        token.ThrowIfCancellationRequested();
        return content;
    }

    /// <summary>Membaca teks dengan deteksi BOM/UTF-8 lalu ANSI sebagai cadangan; RTF dibersihkan.</summary>
    private static string ReadTextFile(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        string text;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        else
        {
            text = new UTF8Encoding(false, false).GetString(bytes);
            int damaged = 0;
            foreach (char ch in text) if (ch == '\uFFFD' && ++damaged > text.Length / 200) break;
            if (damaged > text.Length / 200)
            {
                try { text = Encoding.GetEncoding(1252).GetString(bytes); } catch { }
            }
        }

        if (path.EndsWith(".rtf", StringComparison.OrdinalIgnoreCase))
            text = Regex.Replace(text, @"\\[a-zA-Z]+-?\d*\s?|[{}]", " ");
        return text;
    }

    private static void ExtractPdf(string path, DocumentContent content, CancellationToken token, bool includeCoordinates)
    {
        using var doc = PdfDocument.Open(path);
        foreach (var page in doc.GetPages())
        {
            token.ThrowIfCancellationRequested();
            string text = ContentOrderTextExtractor.GetText(page);
            bool usedOcr = false;
            if (string.IsNullOrWhiteSpace(text) && EnableOcrExtraction && OptionalPdfPageOcrExtractor != null)
            {
                string? ocr = OptionalPdfPageOcrExtractor.Invoke(path, page.Number, token);
                if (!string.IsNullOrWhiteSpace(ocr))
                {
                    text = ocr;
                    usedOcr = true;
                }
            }

            var section = new DocumentSection
            {
                Location = usedOcr ? $"PDF Hal. {page.Number} (OCR)" : $"PDF Hal. {page.Number}",
                PageNumber = page.Number,
                Text = text
            };
            if (includeCoordinates && !usedOcr)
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
                    section.Glyphs.Add(new DocumentGlyph
                    {
                        Start = at, Length = cursor - at,
                        X = box.BottomLeft.X, Y = box.BottomLeft.Y, Width = box.Width, Height = box.Height
                    });
                }
            }
            content.Sections.Add(section);
        }
    }

    private static void ExtractLegacyOrBinaryExcel(string path, DocumentContent content, CancellationToken token)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        do
        {
            token.ThrowIfCancellationRequested();
            string sheetName = string.IsNullOrWhiteSpace(reader.Name) ? "Sheet" : reader.Name;
            int rowIdx = 0;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                rowIdx++;
                var rowValues = new List<string>();
                for (int col = 0; col < reader.FieldCount; col++)
                {
                    object? val = reader.GetValue(col);
                    string? str = val?.ToString();
                    if (!string.IsNullOrWhiteSpace(str))
                        rowValues.Add(str);
                }
                if (rowValues.Count > 0)
                {
                    Add(content, $"Sheet {sheetName} Baris {rowIdx}", string.Join("\t", rowValues));
                }
            }
        } while (reader.NextResult());
    }

    private static void ExtractOpenDocument(ZipArchive zip, string ext, DocumentContent content, CancellationToken token)
    {
        var xml = Read(zip, "content.xml") ?? throw new InvalidDataException("OpenDocument content.xml tidak ditemukan.");
        XNamespace textNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        XNamespace tableNs = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
        XNamespace drawNs = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";

        if (ext == ".ods")
        {
            foreach (var table in xml.Descendants(tableNs + "table"))
            {
                token.ThrowIfCancellationRequested();
                string sheetName = (string?)table.Attribute(tableNs + "name") ?? "Sheet";
                int rowNum = 0;
                foreach (var row in table.Elements(tableNs + "table-row"))
                {
                    token.ThrowIfCancellationRequested();
                    rowNum++;
                    var cells = row.Elements(tableNs + "table-cell")
                        .Select(c => string.Join(" ", c.Descendants(textNs + "p").Select(p => p.Value)).Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    if (cells.Count > 0)
                        Add(content, $"Sheet {sheetName} Baris {rowNum}", string.Join("\t", cells));
                }
            }
            return;
        }

        if (ext == ".odp")
        {
            int slideNum = 0;
            foreach (var page in xml.Descendants(drawNs + "page"))
            {
                token.ThrowIfCancellationRequested();
                slideNum++;
                var lines = page.Descendants().Where(n => n.Name == textNs + "p" || n.Name == textNs + "h")
                    .Select(n => n.Value.Trim())
                    .Where(s => s.Length > 0);
                Add(content, $"Slide {slideNum}", string.Join(Environment.NewLine, lines));
            }
            return;
        }

        // .odt
        int para = 0;
        foreach (var node in xml.Descendants().Where(n => n.Name == textNs + "p" || n.Name == textNs + "h"))
        {
            token.ThrowIfCancellationRequested();
            string text = node.Value;
            if (!string.IsNullOrWhiteSpace(text))
                Add(content, $"ODT ¶{++para}", text);
        }
    }

    private static void ExtractEmail(string path, DocumentContent content, CancellationToken token)
    {
        string raw = File.ReadAllText(path);
        token.ThrowIfCancellationRequested();
        var (headers, body) = SplitEmailHeadersAndBody(raw);

        var headerLines = new List<string>();
        foreach (string key in new[] { "Subject", "From", "To", "Cc", "Date" })
        {
            if (headers.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val))
                headerLines.Add($"{key}: {DecodeMimeHeader(val)}");
        }
        if (headerLines.Count > 0)
            Add(content, "Email Header", string.Join(Environment.NewLine, headerLines));

        string decodedBody = ExtractEmailBodyText(headers, body);
        if (!string.IsNullOrWhiteSpace(decodedBody))
            Add(content, "Email Isi", decodedBody);
    }

    private static (Dictionary<string, string> Headers, string Body) SplitEmailHeadersAndBody(string raw)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int sep = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        int sepLen = 4;
        if (sep < 0)
        {
            sep = raw.IndexOf("\n\n", StringComparison.Ordinal);
            sepLen = 2;
        }

        string headerBlock = sep >= 0 ? raw[..sep] : raw;
        string body = sep >= 0 ? raw[(sep + sepLen)..] : string.Empty;

        string? lastKey = null;
        foreach (string line in headerBlock.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            if ((line.StartsWith(' ') || line.StartsWith('\t')) && lastKey != null)
            {
                headers[lastKey] = headers[lastKey] + " " + line.Trim();
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                string key = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                headers[key] = value;
                lastKey = key;
            }
        }
        return (headers, body);
    }

    private static string ExtractEmailBodyText(Dictionary<string, string> headers, string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;

        string contentType = headers.TryGetValue("Content-Type", out var ct) ? ct : string.Empty;
        string encoding = headers.TryGetValue("Content-Transfer-Encoding", out var cte) ? cte : string.Empty;

        var boundaryMatch = Regex.Match(contentType, @"boundary\s*=\s*""?([^"";\s]+)""?", RegexOptions.IgnoreCase);
        if (boundaryMatch.Success)
        {
            string boundary = "--" + boundaryMatch.Groups[1].Value;
            var parts = body.Split(new[] { boundary }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder();
            string? htmlFallback = null;

            foreach (string part in parts)
            {
                if (part.StartsWith("--", StringComparison.Ordinal)) continue;
                var (partHeaders, partBody) = SplitEmailHeadersAndBody(part.TrimStart('\r', '\n'));
                string partCt = partHeaders.TryGetValue("Content-Type", out var pct) ? pct : string.Empty;
                string partEnc = partHeaders.TryGetValue("Content-Transfer-Encoding", out var pce) ? pce : string.Empty;

                if (partCt.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
                {
                    string nested = ExtractEmailBodyText(partHeaders, partBody);
                    if (!string.IsNullOrWhiteSpace(nested)) sb.AppendLine(nested);
                }
                else if (partCt.Contains("text/plain", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(partCt))
                {
                    string text = DecodeEmailTransfer(partBody, partEnc);
                    if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text);
                }
                else if (partCt.Contains("text/html", StringComparison.OrdinalIgnoreCase) && htmlFallback == null)
                {
                    htmlFallback = StripHtml(DecodeEmailTransfer(partBody, partEnc));
                }
            }
            if (sb.Length > 0) return sb.ToString().Trim();
            return htmlFallback ?? string.Empty;
        }

        string decoded = DecodeEmailTransfer(body, encoding);
        return contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            ? StripHtml(decoded)
            : decoded.Trim();
    }

    private static string DecodeEmailTransfer(string text, string transferEncoding)
    {
        if (transferEncoding.Contains("base64", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string clean = Regex.Replace(text, @"\s+", "");
                return Encoding.UTF8.GetString(Convert.FromBase64String(clean));
            }
            catch { return text; }
        }
        if (transferEncoding.Contains("quoted-printable", StringComparison.OrdinalIgnoreCase))
        {
            return DecodeQuotedPrintable(text);
        }
        return text;
    }

    private static string DecodeQuotedPrintable(string input)
    {
        string unwrapped = input.Replace("=\r\n", string.Empty).Replace("=\n", string.Empty);
        var bytes = new List<byte>(unwrapped.Length);
        for (int i = 0; i < unwrapped.Length; i++)
        {
            if (unwrapped[i] == '=' && i + 2 < unwrapped.Length &&
                int.TryParse(unwrapped.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out int b))
            {
                bytes.Add((byte)b);
                i += 2;
            }
            else
            {
                bytes.Add((byte)unwrapped[i]);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static string DecodeMimeHeader(string value)
    {
        return Regex.Replace(value, @"=\?([^?]+)\?([BQ])\?([^?]+)\?=", m =>
        {
            try
            {
                var enc = Encoding.GetEncoding(m.Groups[1].Value);
                string kind = m.Groups[2].Value.ToUpperInvariant();
                string payload = m.Groups[3].Value;
                byte[] raw = kind == "B"
                    ? Convert.FromBase64String(payload)
                    : Encoding.ASCII.GetBytes(DecodeQuotedPrintable(payload.Replace('_', ' ')));
                return enc.GetString(raw);
            }
            catch { return m.Value; }
        }, RegexOptions.IgnoreCase);
    }

    private static string StripHtml(string html)
    {
        string noScripts = Regex.Replace(html, @"<(script|style)[^>]*>[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        string noTags = Regex.Replace(noScripts, @"<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(noTags), @"\s+", " ").Trim();
    }

    private static void ExtractZipArchive(string path, DocumentContent content, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(path);
        int inspected = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name) || entry.Length <= 0 || entry.Length > MaxZipEntryUncompressedBytes)
                continue;

            string innerExt = Path.GetExtension(entry.Name).ToLowerInvariant();
            if (!SupportedExtensions.Contains(innerExt) || innerExt == ".zip")
                continue;

            if (++inspected > MaxZipEntriesToInspect) break;

            try
            {
                if (innerExt is ".txt" or ".md" or ".csv" or ".log" or ".json" or ".xml" or ".ini" or ".yaml" or ".yml")
                {
                    using var stream = entry.Open();
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    Add(content, $"ZIP: {entry.FullName}", reader.ReadToEnd());
                }
                else
                {
                    using var mem = new MemoryStream();
                    using (var stream = entry.Open()) stream.CopyTo(mem);
                    mem.Position = 0;
                    if (innerExt is ".docx" or ".xlsx" or ".xlsm" or ".pptx" or ".odt" or ".ods" or ".odp")
                    {
                        using var innerZip = new ZipArchive(mem, ZipArchiveMode.Read);
                        var innerDoc = new DocumentContent();
                        if (innerExt == ".docx") ExtractWord(innerZip, innerDoc, token);
                        else if (innerExt == ".pptx") ExtractPresentation(innerZip, innerDoc, token);
                        else if (innerExt is ".xlsx" or ".xlsm") ExtractWorkbook(innerZip, innerDoc, token);
                        else ExtractOpenDocument(innerZip, innerExt, innerDoc, token);

                        foreach (var sec in innerDoc.Sections)
                            Add(content, $"ZIP: {entry.FullName} ({sec.Location})", sec.Text);
                    }
                    else if (innerExt == ".pdf")
                    {
                        using var doc = PdfDocument.Open(mem);
                        foreach (var page in doc.GetPages())
                        {
                            token.ThrowIfCancellationRequested();
                            Add(content, $"ZIP: {entry.FullName} (Hal. {page.Number})", ContentOrderTextExtractor.GetText(page));
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* Skip corrupt/encrypted single archive entry */ }
        }
    }

    private static void Add(DocumentContent content, string location, string text) =>
        content.Sections.Add(new DocumentSection { Location = location, Text = text });

    private static XDocument? Read(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        if (entry == null) return null;
        using var stream = entry.Open();
        using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            MaxCharactersInDocument = 64L * 1024 * 1024
        });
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
