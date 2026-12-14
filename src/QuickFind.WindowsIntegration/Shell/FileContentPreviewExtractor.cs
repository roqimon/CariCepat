using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Xml;
using UglyToad.PdfPig;

namespace QuickFind.WindowsIntegration.Shell;

public class FileContentPreviewResult
{
    public string ContentType { get; set; } = "Text"; // Text, Image, FolderList, Table, Binary
    public string? TextContent { get; set; }
    public BitmapSource? ImageContent { get; set; }
    public List<string>? FolderItems { get; set; }
    public List<List<string>>? TableRows { get; set; }
    public List<string>? TableHeaders { get; set; }
    public string SummaryText { get; set; } = "";
}

public static class FileContentPreviewExtractor
{
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".json", ".xml", ".html", ".css", ".js", ".ts", ".cs",
        ".py", ".md", ".yaml", ".yml", ".ini", ".conf", ".sql", ".bat", ".cmd", ".ps1", ".sh", ".rtf"
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico", ".webp"
    };

    public static async Task<FileContentPreviewResult> GetPreviewAsync(string path, bool isDirectory)
    {
        return await Task.Run(() =>
        {
            var result = new FileContentPreviewResult();

            try
            {
                if (isDirectory)
                {
                    if (Directory.Exists(path))
                    {
                        var di = new DirectoryInfo(path);
                        var items = new List<string>();
                        int count = 0;
                        foreach (var entry in di.EnumerateFileSystemInfos())
                        {
                            bool isSubDir = (entry.Attributes & FileAttributes.Directory) != 0;
                            items.Add($"{(isSubDir ? "📁" : "📄")} {entry.Name}");
                            count++;
                            if (count >= 15) break;
                        }
                        result.ContentType = "FolderList";
                        result.FolderItems = items;
                        result.SummaryText = $"{count}+ item di dalam folder ini";
                        return result;
                    }
                }

                if (!File.Exists(path))
                {
                    result.ContentType = "Text";
                    result.TextContent = "File tidak ditemukan atau drive sedang offline.";
                    return result;
                }

                var ext = Path.GetExtension(path);

                // 1. Image Preview
                if (ImageExtensions.Contains(ext))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(path);
                        bi.DecodePixelWidth = 320; // Optimize thumbnail load
                        bi.EndInit();
                        bi.Freeze();

                        result.ContentType = "Image";
                        result.ImageContent = bi;
                        result.SummaryText = $"Gambar ({bi.PixelWidth} × {bi.PixelHeight})";
                        return result;
                    }
                    catch
                    {
                        // Fallback
                    }
                }

                // 2. Text / Source Code / Log / CSV Preview
                if (TextExtensions.Contains(ext))
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    var sb = new StringBuilder();
                    int lines = 0;
                    while (sr.ReadLine() is { } line && lines < 30)
                    {
                        sb.AppendLine(line);
                        lines++;
                    }
                    result.ContentType = "Text";
                    result.TextContent = sb.ToString();
                    result.SummaryText = $"Pratinjau {lines} baris teks";
                    return result;
                }

                // 3. PDF Document Preview (.pdf) via PdfPig
                if (ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var pdfPreview = ExtractPdfPreview(path);
                    if (pdfPreview != null) return pdfPreview;
                }

                // 4. Word Document (.docx / .doc) Quick Preview
                if (ext.Equals(".docx", StringComparison.OrdinalIgnoreCase))
                {
                    var docxPreview = ExtractDocxPreview(path);
                    if (docxPreview != null) return docxPreview;
                }

                if (ext.Equals(".doc", StringComparison.OrdinalIgnoreCase))
                {
                    var docText = QuickFind.ApplicationCore.LegacyWordDocExtractor.ExtractText(path);
                    if (!string.IsNullOrWhiteSpace(docText))
                    {
                        return new FileContentPreviewResult
                        {
                            ContentType = "Text",
                            TextContent = docText,
                            SummaryText = "Dokumen Microsoft Word (.doc)"
                        };
                    }
                }

                // 5. PowerPoint Presentation (.pptx) Quick Preview
                if (ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase))
                {
                    var pptxPreview = ExtractPptxPreview(path);
                    if (pptxPreview != null) return pptxPreview;
                }

                // 6. Excel Spreadsheet (.xlsx) Quick Preview (sharedStrings + fallback sheet1)
                if (ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".xlsm", StringComparison.OrdinalIgnoreCase))
                {
                    var excelPreview = ExtractExcelPreview(path);
                    if (excelPreview != null) return excelPreview;
                }

                // 6b. OpenDocument (.odt, .ods, .odp), Email (.eml), and Archive (.zip) Preview
                if (ext.Equals(".odt", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".ods", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".odp", StringComparison.OrdinalIgnoreCase))
                {
                    var odPreview = ExtractOpenDocumentPreview(path, ext);
                    if (odPreview != null) return odPreview;
                }

                if (ext.Equals(".eml", StringComparison.OrdinalIgnoreCase))
                {
                    var emlPreview = ExtractEmailPreview(path);
                    if (emlPreview != null) return emlPreview;
                }

                if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    var zipPreview = ExtractZipPreview(path);
                    if (zipPreview != null) return zipPreview;
                }

                // 7. Legacy Excel / Word (.xls, .doc) or binary office fallback
                if (ext.Equals(".xls", StringComparison.OrdinalIgnoreCase) || ext.Equals(".doc", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ppt", StringComparison.OrdinalIgnoreCase))
                {
                    var legacyPreview = ExtractLegacyOfficeStrings(path, ext);
                    if (legacyPreview != null) return legacyPreview;
                }

                // 8. Default / Binary Info
                result.ContentType = "Binary";
                result.SummaryText = $"File biner ({ext.ToUpperInvariant()}) - Tidak mendukung pratinjau langsung.";
                return result;
            }
            catch (Exception ex)
            {
                result.ContentType = "Text";
                result.TextContent = $"Tidak dapat membaca pratinjau: {ex.Message}";
                return result;
            }
        });
    }

    private static FileContentPreviewResult? ExtractPdfPreview(string path)
    {
        try
        {
            using var document = PdfDocument.Open(path);
            var sb = new StringBuilder();
            int totalPages = document.NumberOfPages;
            int pagesToRead = Math.Min(2, totalPages);

            for (int p = 1; p <= pagesToRead; p++)
            {
                var page = document.GetPage(p);
                string text = page.Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (pagesToRead > 1)
                    {
                        sb.AppendLine($"--- Halaman {p} ---");
                    }
                    sb.AppendLine(text.Trim());
                }
            }

            string content = sb.ToString().Trim();
            if (string.IsNullOrEmpty(content))
            {
                content = "(Dokumen PDF berupa scan gambar tanpa teks terbaca)";
            }

            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = content,
                SummaryText = $"Dokumen PDF ({totalPages} halaman)"
            };
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractDocxPreview(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = zip.GetEntry("word/document.xml");
            if (entry == null) return null;

            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream);
            var sb = new StringBuilder();
            int count = 0;

            while (reader.Read() && count < 35)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Name == "w:t")
                {
                    string text = reader.ReadElementContentAsString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.Append(text).Append(' ');
                        count++;
                    }
                }
                else if (reader.NodeType == XmlNodeType.Element && (reader.Name == "w:p" || reader.Name == "w:br"))
                {
                    sb.AppendLine();
                }
            }

            string clean = Regex.Replace(sb.ToString().Trim(), @"[ \t]+", " ");
            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = string.IsNullOrEmpty(clean) ? "(Dokumen Word kosong)" : clean,
                SummaryText = "Dokumen Microsoft Word (.docx)"
            };
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractPptxPreview(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var sb = new StringBuilder();
            int slideCount = 0;

            for (int i = 1; i <= 5; i++)
            {
                var entry = zip.GetEntry($"ppt/slides/slide{i}.xml");
                if (entry == null) break;
                slideCount++;

                using var stream = entry.Open();
                using var reader = XmlReader.Create(stream);
                sb.AppendLine($"[Slide {i}]");

                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "a:t")
                    {
                        string val = reader.ReadElementContentAsString();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            sb.AppendLine("• " + val);
                        }
                    }
                }
                sb.AppendLine();
            }

            if (slideCount == 0) return null;

            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = sb.ToString().Trim(),
                SummaryText = $"Presentasi PowerPoint ({slideCount}+ slide)"
            };
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractExcelPreview(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            // 1. Baca sheet1.xml terlebih dahulu (maks 35 baris) agar hanya indeks sharedStrings yang dibutuhkan saja yang dibaca
            var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml");
            if (sheetEntry == null) return null;

            using var sheetStream = sheetEntry.Open();
            using var sheetReader = XmlReader.Create(sheetStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });

            var rawRows = new List<Dictionary<int, (string Raw, string? Type)>>();
            Dictionary<int, (string Raw, string? Type)>? currentRow = null;
            int currentColColIndex = -1;
            string? currentCellType = null;
            bool inVal = false;
            var valBuffer = new StringBuilder();
            var neededIndices = new HashSet<int>();
            int maxNeededIdx = -1;

            while (sheetReader.Read())
            {
                if (sheetReader.NodeType == XmlNodeType.Element)
                {
                    if (sheetReader.Name == "row")
                    {
                        currentRow = new Dictionary<int, (string, string?)>();
                        rawRows.Add(currentRow);
                        if (rawRows.Count > 35) break;
                    }
                    else if (sheetReader.Name == "c" && currentRow != null)
                    {
                        currentCellType = sheetReader.GetAttribute("t");
                        currentColColIndex = ParseColumnIndex(sheetReader.GetAttribute("r"));
                        valBuffer.Clear();
                    }
                    else if (sheetReader.Name is "v" or "t")
                    {
                        inVal = true;
                    }
                }
                else if (sheetReader.NodeType == XmlNodeType.EndElement)
                {
                    if (sheetReader.Name is "v" or "t")
                    {
                        inVal = false;
                        if (currentRow != null && currentColColIndex >= 0)
                        {
                            string raw = valBuffer.ToString();
                            if (currentCellType == "s" && int.TryParse(raw, out int sstIdx) && sstIdx >= 0)
                            {
                                neededIndices.Add(sstIdx);
                                if (sstIdx > maxNeededIdx) maxNeededIdx = sstIdx;
                            }
                            currentRow[currentColColIndex] = (raw, currentCellType);
                        }
                    }
                }
                else if (inVal && (sheetReader.NodeType == XmlNodeType.Text || sheetReader.NodeType == XmlNodeType.SignificantWhitespace))
                {
                    valBuffer.Append(sheetReader.Value);
                }
            }

            if (rawRows.Count == 0) return null;

            // 2. Baca sharedStrings.xml hanya sampai maxNeededIdx (tidak memuat seluruh kamus workbook raksasa)
            var sharedStrings = new Dictionary<int, string>();
            var sstEntry = maxNeededIdx >= 0 ? zip.GetEntry("xl/sharedStrings.xml") : null;
            if (sstEntry != null)
            {
                using var sstStream = sstEntry.Open();
                using var reader = XmlReader.Create(sstStream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
                int idx = 0;
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "si")
                    {
                        if (neededIndices.Contains(idx))
                        {
                            using var sub = reader.ReadSubtree();
                            var sb = new StringBuilder();
                            while (sub.Read())
                            {
                                if (sub.NodeType == XmlNodeType.Element && sub.Name == "t")
                                    sb.Append(sub.ReadElementContentAsString());
                            }
                            sharedStrings[idx] = sb.ToString();
                        }
                        if (idx >= maxNeededIdx) break;
                        idx++;
                    }
                }
            }

            // Cari kolom maksimum (maksimal 8-10 kolom untuk tampilan preview yang rapi)
            int maxCol = 0;
            foreach (var r in rawRows)
            {
                foreach (var k in r.Keys)
                {
                    if (k > maxCol && k < 12) maxCol = k;
                }
            }
            int totalCols = Math.Max(1, Math.Min(10, maxCol + 1));

            var headers = new List<string>();
            for (int c = 0; c < totalCols; c++) headers.Add(GetColumnLetter(c));

            var tableRows = new List<List<string>>();
            var textTable = new StringBuilder();

            for (int r = 0; r < rawRows.Count; r++)
            {
                var rowDict = rawRows[r];
                var rowList = new List<string>(totalCols);
                for (int c = 0; c < totalCols; c++)
                {
                    string? val = null;
                    if (rowDict.TryGetValue(c, out var cell))
                    {
                        val = cell.Type == "s" && int.TryParse(cell.Raw, out int idx) && sharedStrings.TryGetValue(idx, out var s)
                            ? s
                            : cell.Raw;
                    }
                    if (c == 0 && !string.IsNullOrWhiteSpace(val) &&
                        double.TryParse(val, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double oaDate) &&
                        oaDate >= 36526 && oaDate <= 60000)
                    {
                        val = DateTime.FromOADate(oaDate).ToString("dd/MM/yyyy");
                    }
                    rowList.Add(val ?? "");
                }
                tableRows.Add(rowList);
                textTable.AppendLine(string.Join("\t| ", rowList.Select(x => string.IsNullOrWhiteSpace(x) ? "-" : x)));
            }

            return new FileContentPreviewResult
            {
                ContentType = "Table",
                TableHeaders = headers,
                TableRows = tableRows,
                TextContent = textTable.ToString(),
                SummaryText = $"Excel Spreadsheet ({tableRows.Count} baris × {totalCols} kolom)"
            };
        }
        catch
        {
            return null;
        }
    }

    private static int ParseColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;
        int col = 0;
        int letters = 0;
        for (int i = 0; i < cellRef.Length; i++)
        {
            char ch = char.ToUpperInvariant(cellRef[i]);
            if (ch >= 'A' && ch <= 'Z')
            {
                col = col * 26 + (ch - 'A' + 1);
                letters++;
            }
            else break;
        }
        return letters > 0 ? col - 1 : -1;
    }

    private static string GetColumnLetter(int colIndex)
    {
        int dividend = colIndex + 1;
        string colName = "";
        while (dividend > 0)
        {
            int modulo = (dividend - 1) % 26;
            colName = (char)('A' + modulo) + colName;
            dividend = (dividend - modulo) / 26;
        }
        return colName;
    }

    private static FileContentPreviewResult? ExtractLegacyOfficeStrings(string path, string ext)
    {
        try
        {
            // Ekstraksi printable ASCII / Unicode string dari binary OLE file
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buffer = new byte[Math.Min(fs.Length, 65536)]; // Baca header 64KB
            int read = fs.Read(buffer, 0, buffer.Length);

            var sb = new StringBuilder();
            var word = new StringBuilder();
            int count = 0;

            for (int i = 0; i < read && count < 25; i++)
            {
                char c = (char)buffer[i];
                if (c >= 32 && c <= 126)
                {
                    word.Append(c);
                }
                else
                {
                    if (word.Length >= 5)
                    {
                        string s = word.ToString();
                        // Filter out garbage / non-words
                        if (Regex.IsMatch(s, @"^[a-zA-Z0-9_\-\.\s,]+$"))
                        {
                            sb.AppendLine("• " + s);
                            count++;
                        }
                    }
                    word.Clear();
                }
            }

            if (count > 0)
            {
                return new FileContentPreviewResult
                {
                    ContentType = "Text",
                    TextContent = sb.ToString(),
                    SummaryText = $"Dokumen Office Klasik ({ext.ToUpperInvariant()})"
                };
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractOpenDocumentPreview(string path, string ext)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = zip.GetEntry("content.xml");
            if (entry == null) return null;

            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var sb = new StringBuilder();
            int lines = 0;
            while (reader.Read() && lines < 40)
            {
                if (reader.NodeType == XmlNodeType.Element && (reader.LocalName == "p" || reader.LocalName == "h"))
                {
                    string text = reader.ReadElementContentAsString().Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        sb.AppendLine(text);
                        lines++;
                    }
                }
            }
            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = sb.Length > 0 ? sb.ToString().Trim() : "(Dokumen OpenDocument kosong)",
                SummaryText = $"Dokumen OpenDocument ({ext.ToUpperInvariant()})"
            };
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractEmailPreview(string path)
    {
        try
        {
            var lines = File.ReadLines(path).Take(60);
            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = string.Join(Environment.NewLine, lines),
                SummaryText = "Pratinjau Email (.eml)"
            };
        }
        catch
        {
            return null;
        }
    }

    private static FileContentPreviewResult? ExtractZipPreview(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var items = new List<string>();
            int total = 0;
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                total++;
                if (items.Count < 30)
                    items.Add($"📦 {entry.FullName} ({entry.Length:N0} B)");
            }
            return new FileContentPreviewResult
            {
                ContentType = "Text",
                TextContent = items.Count > 0 ? string.Join(Environment.NewLine, items) : "(Arsip ZIP kosong)",
                SummaryText = $"Arsip ZIP ({total} file)"
            };
        }
        catch
        {
            return null;
        }
    }
}
