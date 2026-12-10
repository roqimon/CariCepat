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

            // 1. Baca shared strings (indeks ke teks)
            var sharedStrings = new List<string>();
            var sstEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (sstEntry != null)
            {
                using var sstStream = sstEntry.Open();
                using var reader = XmlReader.Create(sstStream);
                var currentText = new StringBuilder();
                bool inT = false;

                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "t")
                    {
                        inT = true;
                    }
                    else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "t")
                    {
                        inT = false;
                    }
                    else if (inT && (reader.NodeType == XmlNodeType.Text || reader.NodeType == XmlNodeType.SignificantWhitespace))
                    {
                        currentText.Append(reader.Value);
                    }
                    else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "si")
                    {
                        sharedStrings.Add(currentText.ToString());
                        currentText.Clear();
                    }
                }
            }

            // 2. Baca sheet1.xml untuk membentuk sel dan baris
            var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml");
            if (sheetEntry == null) return null;

            using var sheetStream = sheetEntry.Open();
            using var sheetReader = XmlReader.Create(sheetStream);

            var rawRows = new List<Dictionary<int, string>>();
            Dictionary<int, string>? currentRow = null;
            int currentColColIndex = -1;
            string? currentCellType = null;
            bool inVal = false;
            string valBuffer = "";

            while (sheetReader.Read())
            {
                if (sheetReader.NodeType == XmlNodeType.Element)
                {
                    if (sheetReader.Name == "row")
                    {
                        currentRow = new Dictionary<int, string>();
                        rawRows.Add(currentRow);
                        if (rawRows.Count > 35) break; // Cukup 35 baris pertama agar instan
                    }
                    else if (sheetReader.Name == "c" && currentRow != null)
                    {
                        currentCellType = sheetReader.GetAttribute("t");
                        string? cellRef = sheetReader.GetAttribute("r"); // e.g. "A1", "C4"
                        currentColColIndex = ParseColumnIndex(cellRef);
                        valBuffer = "";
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
                            string cellText = valBuffer;
                            if (currentCellType == "s" && int.TryParse(valBuffer, out int sstIdx) && sstIdx >= 0 && sstIdx < sharedStrings.Count)
                            {
                                cellText = sharedStrings[sstIdx];
                            }
                            currentRow[currentColColIndex] = cellText;
                        }
                    }
                }
                else if (inVal && (sheetReader.NodeType == XmlNodeType.Text || sheetReader.NodeType == XmlNodeType.SignificantWhitespace))
                {
                    valBuffer += sheetReader.Value;
                }
            }

            if (rawRows.Count == 0) return null;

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

            // Bentuk header tabel A, B, C, ...
            var headers = new List<string>();
            for (int c = 0; c < totalCols; c++)
            {
                headers.Add(GetColumnLetter(c));
            }

            var tableRows = new List<List<string>>();
            var textTable = new StringBuilder();

            for (int r = 0; r < rawRows.Count; r++)
            {
                var rowDict = rawRows[r];
                var rowList = new List<string>(totalCols);
                for (int c = 0; c < totalCols; c++)
                {
                    rowDict.TryGetValue(c, out string? val);
                    if (c == 0 && !string.IsNullOrWhiteSpace(val) &&
                        double.TryParse(val, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double oaDate) &&
                        oaDate >= 36526 && oaDate <= 60000)
                    {
                        val = DateTime.FromOADate(oaDate).ToString("dd/MM/yyyy");
                    }
                    rowList.Add(val ?? "");
                }
                tableRows.Add(rowList);

                // Buat representasi teks baris juga sebagai cadangan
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
}
