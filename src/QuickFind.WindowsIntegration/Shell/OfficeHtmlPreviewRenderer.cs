using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ExcelDataReader;

namespace QuickFind.WindowsIntegration.Shell;

/// <summary>
/// Stage-1 instant (&lt;40 ms) visual HTML renderer for Excel, Word, and PowerPoint files inside WebView2.
/// Preserves colors, styles, tables, alignment, slide cards, and embedded media without spawning Office COM.
/// </summary>
public static class OfficeHtmlPreviewRenderer
{
    private const int MaxExcelSheets = 12;
    private const int MaxExcelRows = 250;
    private const int MaxExcelCols = 64;
    private const int MaxWordBlocks = 160;
    private const int MaxPptSlides = 14;
    private const int MaxEmbeddedImageBudgetBytes = 900 * 1024;
    private const int MaxEmbeddedImagePixelWidth = 720;
    private const int MaxEmbeddedImageSourceBytes = 4 * 1024 * 1024;

    static OfficeHtmlPreviewRenderer()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static bool SupportsExtension(string ext) => ext.ToLowerInvariant() is
        ".xlsx" or ".xlsm" or ".xls" or ".xlsb" or ".docx" or ".doc" or ".pptx" or ".ppt";

    public static string? RenderHtml(string filePath, bool isDarkTheme, string? highlightQuery = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (!SupportsExtension(ext)) return null;

        try
        {
            return ext switch
            {
                ".xlsx" or ".xlsm" => RenderXlsx(filePath, isDarkTheme, highlightQuery),
                ".xls" or ".xlsb" => RenderLegacyExcel(filePath, isDarkTheme, highlightQuery),
                ".docx" => RenderDocx(filePath, isDarkTheme, highlightQuery),
                ".doc" => RenderPlainPaper(Path.GetFileName(filePath),
                    QuickFind.ApplicationCore.LegacyWordDocExtractor.ExtractText(filePath, 15000) ?? string.Empty,
                    "Dokumen Word (.doc)", isDarkTheme, highlightQuery),
                ".pptx" => RenderPptx(filePath, isDarkTheme, highlightQuery),
                ".ppt" => RenderPlainPaper(Path.GetFileName(filePath),
                    ExtractPrintableStrings(filePath),
                    "Presentasi PowerPoint (.ppt)", isDarkTheme, highlightQuery),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    #region Excel (.xlsx / .xlsm / .xls / .xlsb)

    private sealed record ExcelBorderCss(string? Top, string? Right, string? Bottom, string? Left);
    private sealed record ExcelCellStyle(string? BgHex, string? FgHex, bool Bold, bool Italic, bool Underline, string? Align, string? VAlign, bool WrapText, int NumFmtId, string? FormatCode, ExcelBorderCss? Borders);
    private sealed record ExcelCellData(int Row, int Col, string RawValue, string Type, int StyleIdx);
    private sealed record ExcelMergeRange(int StartRow, int StartCol, int EndRow, int EndCol);
    private sealed record ExcelAnchoredImage(int Row, int Col, string DataUri, int MaxWidthPx, int MaxHeightPx);
    private sealed record ExcelTableRegion(int StartRow, int StartCol, int EndRow, int EndCol, bool HasHeader, bool HasTotals, bool RowStripes, string HeaderBg, string HeaderFg, string StripeBg);
    private sealed record ExcelCfRule(int StartRow, int StartCol, int EndRow, int EndCol, string Type, string? Op, string? F1, string? F2, string? Text, int DxfId, int Priority);
    private sealed record ExcelParsedSheet(
        string Name,
        List<ExcelCellData> Cells,
        int MaxRow,
        int MaxCol,
        Dictionary<int, double> ColWidths,
        Dictionary<int, int> ColStyles,
        Dictionary<int, int> RowStyles,
        HashSet<int> HiddenCols,
        HashSet<int> HiddenRows,
        List<ExcelMergeRange> Merges,
        List<ExcelAnchoredImage> Images,
        List<ExcelTableRegion> Tables,
        List<ExcelCfRule> CfRules,
        bool TruncatedRows,
        bool TruncatedCols);

    private static string RenderXlsx(string filePath, bool isDarkTheme, string? highlightQuery)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var themeColors = ParseThemeColors(zip);
        var (styles, dxfs) = ParseExcelStyles(zip, themeColors);
        var sheets = ParseWorkbookSheets(zip);
        if (sheets.Count == 0) return RenderFallbackInfo("Workbook kosong", isDarkTheme);

        // Stream each visible sheet first to discover only the sharedStrings indices actually needed
        var parsedSheets = new List<ExcelParsedSheet>();
        var neededSst = new HashSet<int>();
        int maxNeededSst = -1;
        int imageBytesUsed = 0;

        foreach (var (name, entryPath) in sheets.Take(MaxExcelSheets))
        {
            var entry = zip.GetEntry(entryPath);
            if (entry == null) continue;

            var cells = new List<ExcelCellData>();
            var colWidths = new Dictionary<int, double>();
            var colStyles = new Dictionary<int, int>();
            var rowStyles = new Dictionary<int, int>();
            var hiddenCols = new HashSet<int>();
            var hiddenRows = new HashSet<int>();
            var merges = new List<ExcelMergeRange>();
            var sheetImages = new List<ExcelAnchoredImage>();
            var cfRules = new List<ExcelCfRule>();
            var tableRelIds = new List<string>();
            string? drawingRelId = null;
            int maxRow = 0, maxCol = 0;
            bool truncatedRows = false, truncatedCols = false;

            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });

            int curRow = 0;
            int lastColInRow = -1;
            bool readNext = reader.Read();
            while (readNext)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    readNext = reader.Read();
                    continue;
                }

                string local = reader.LocalName;
                if (local == "col")
                {
                    bool isHiddenCol = reader.GetAttribute("hidden") is "1" or "true";
                    bool hasWidth = double.TryParse(reader.GetAttribute("width"), NumberStyles.Float, CultureInfo.InvariantCulture, out double w);
                    bool hasColStyle = int.TryParse(reader.GetAttribute("style"), out int colStyleIdx) && colStyleIdx > 0;
                    if (int.TryParse(reader.GetAttribute("min"), out int minC) &&
                        int.TryParse(reader.GetAttribute("max"), out int maxC))
                    {
                        int cappedMax = Math.Min(MaxExcelCols - 1, maxC - 1);
                        for (int c = Math.Max(0, minC - 1); c <= cappedMax; c++)
                        {
                            if (hasWidth) colWidths[c] = w;
                            if (hasColStyle) colStyles[c] = colStyleIdx;
                            if (isHiddenCol) hiddenCols.Add(c);
                        }
                    }
                    readNext = reader.Read();
                }
                else if (local == "row")
                {
                    if (int.TryParse(reader.GetAttribute("r"), out int rNum)) curRow = rNum;
                    else curRow++;
                    lastColInRow = -1;

                    if (curRow > MaxExcelRows)
                    {
                        truncatedRows = true;
                        reader.Skip();
                        readNext = !reader.EOF;
                        continue;
                    }

                    if (int.TryParse(reader.GetAttribute("s"), out int rStyle) && rStyle > 0)
                        rowStyles[curRow] = rStyle;
                    if (reader.GetAttribute("hidden") is "1" or "true")
                        hiddenRows.Add(curRow);

                    readNext = reader.Read();
                }
                else if (local == "c" && curRow >= 1 && curRow <= MaxExcelRows)
                {
                    string? cellRef = reader.GetAttribute("r");
                    int colIdx = ParseExcelColumnIndex(cellRef);
                    if (colIdx < 0) colIdx = lastColInRow + 1;
                    lastColInRow = colIdx;

                    if (colIdx >= MaxExcelCols)
                    {
                        truncatedCols = true;
                        if (!reader.IsEmptyElement)
                        {
                            reader.Skip();
                            readNext = !reader.EOF;
                            continue;
                        }
                        readNext = reader.Read();
                        continue;
                    }

                    string cellType = reader.GetAttribute("t") ?? string.Empty;
                    string? sAttr = reader.GetAttribute("s");
                    int styleIdx = int.TryParse(sAttr, out int sIdx) ? sIdx : -1;
                    string rawVal = string.Empty;

                    if (!reader.IsEmptyElement)
                    {
                        using var sub = reader.ReadSubtree();
                        while (sub.Read())
                        {
                            if (sub.NodeType != XmlNodeType.Element) continue;
                            if (sub.LocalName == "rPh")
                            {
                                sub.Skip();
                                continue;
                            }
                            if (sub.LocalName is "v" or "t")
                            {
                                rawVal += sub.ReadElementContentAsString();
                            }
                        }
                    }

                    if (cellType == "s" && int.TryParse(rawVal, out int sstIdx) && sstIdx >= 0)
                    {
                        neededSst.Add(sstIdx);
                        if (sstIdx > maxNeededSst) maxNeededSst = sstIdx;
                    }

                    if (!string.IsNullOrEmpty(rawVal) || styleIdx > 0)
                    {
                        cells.Add(new ExcelCellData(curRow, colIdx, rawVal, cellType, styleIdx));
                        if (curRow > maxRow) maxRow = curRow;
                        if (colIdx + 1 > maxCol) maxCol = colIdx + 1;
                    }
                    readNext = reader.Read();
                }
                else if (local == "mergeCell")
                {
                    if (TryParseMergeRange(reader.GetAttribute("ref"), out var mr))
                    {
                        if (mr.EndRow > MaxExcelRows) truncatedRows = true;
                        if (mr.EndCol >= MaxExcelCols) truncatedCols = true;
                        if (mr.StartRow <= MaxExcelRows && mr.StartCol < MaxExcelCols)
                        {
                            merges.Add(mr);
                            if (mr.EndRow <= MaxExcelRows && mr.EndRow > maxRow) maxRow = mr.EndRow;
                            int cappedCol = Math.Min(MaxExcelCols, mr.EndCol + 1);
                            if (cappedCol > maxCol) maxCol = cappedCol;
                        }
                    }
                    readNext = reader.Read();
                }
                else if (local == "conditionalFormatting")
                {
                    string? sqref = reader.GetAttribute("sqref");
                    using var sub = reader.ReadSubtree();
                    var cfDoc = XDocument.Load(sub);
                    ParseConditionalFormattingBlock(sqref, cfDoc.Root, cfRules);
                    readNext = reader.Read();
                }
                else if (local == "drawing")
                {
                    drawingRelId ??= reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                                  ?? reader.GetAttribute("r:id");
                    readNext = reader.Read();
                }
                else if (local == "tablePart")
                {
                    string? tRel = reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                                ?? reader.GetAttribute("r:id");
                    if (!string.IsNullOrEmpty(tRel)) tableRelIds.Add(tRel);
                    readNext = reader.Read();
                }
                else
                {
                    readNext = reader.Read();
                }
            }

            // Include styled rows/cols in visible bounds if there is data, or if sheet only has styled header rows
            foreach (int rKey in rowStyles.Keys)
            {
                if (rKey <= maxRow && rKey > maxRow) maxRow = rKey;
            }

            var sheetRels = (!string.IsNullOrEmpty(drawingRelId) || tableRelIds.Count > 0)
                ? ReadRelationships(zip, entryPath)
                : new Dictionary<string, string>();

            if (!string.IsNullOrEmpty(drawingRelId) && sheetRels.TryGetValue(drawingRelId, out string? drawingPath))
            {
                sheetImages = ParseSheetDrawingImages(zip, drawingPath, MaxExcelRows, MaxExcelCols, ref imageBytesUsed);
            }

            var tables = ParseSheetTables(zip, sheetRels, tableRelIds, ref maxRow, ref maxCol);

            parsedSheets.Add(new ExcelParsedSheet(
                name,
                cells,
                Math.Max(1, maxRow),
                Math.Max(1, Math.Min(MaxExcelCols, maxCol)),
                colWidths,
                colStyles,
                rowStyles,
                hiddenCols,
                hiddenRows,
                merges,
                sheetImages,
                tables,
                cfRules,
                truncatedRows,
                truncatedCols));
        }

        var sstMap = ReadNeededSharedStrings(zip, neededSst, maxNeededSst);
        return BuildExcelHtml(Path.GetFileName(filePath), parsedSheets, styles, dxfs, sstMap, isDarkTheme, highlightQuery);
    }

    private static string RenderLegacyExcel(string filePath, bool isDarkTheme, string? highlightQuery)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateReader(fs);

        var parsedSheets = new List<ExcelParsedSheet>();
        int sheetIdx = 0;
        do
        {
            if (++sheetIdx > MaxExcelSheets) break;
            string name = string.IsNullOrWhiteSpace(reader.Name) ? $"Sheet{sheetIdx}" : reader.Name;
            var cells = new List<ExcelCellData>();
            int row = 0, maxCol = 1;
            bool truncatedRows = false, truncatedCols = false;
            while (reader.Read())
            {
                if (row >= MaxExcelRows)
                {
                    truncatedRows = true;
                    break;
                }
                row++;
                if (reader.FieldCount > MaxExcelCols) truncatedCols = true;
                int cols = Math.Min(MaxExcelCols, reader.FieldCount);
                if (cols > maxCol) maxCol = cols;
                for (int c = 0; c < cols; c++)
                {
                    object? val = reader.GetValue(c);
                    string text = val is DateTime dt
                        ? dt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)
                        : val is double d
                            ? d.ToString("#,##0.##", CultureInfo.CurrentCulture)
                            : val?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(text))
                        cells.Add(new ExcelCellData(row, c, text, "inline", -1));
                }
            }
            parsedSheets.Add(new ExcelParsedSheet(
                name, cells, Math.Max(1, row), maxCol,
                new(), new(), new(), new(), new(), new(), new(), new(), new(),
                truncatedRows, truncatedCols));
        } while (reader.NextResult());

        return BuildExcelHtml(
            Path.GetFileName(filePath),
            parsedSheets,
            new List<ExcelCellStyle>(),
            new List<ExcelCellStyle>(),
            new Dictionary<int, string>(),
            isDarkTheme,
            highlightQuery);
    }

    private static string BuildExcelHtml(
        string fileName,
        List<ExcelParsedSheet> sheets,
        List<ExcelCellStyle> styles,
        List<ExcelCellStyle> dxfs,
        Dictionary<int, string> sstMap,
        bool isDarkTheme,
        string? highlightQuery)
    {
        var sb = new StringBuilder();
        string pageBg = isDarkTheme ? "#16191F" : "#F3F4F6";
        string barBg = isDarkTheme ? "#1F242D" : "#FFFFFF";
        string border = isDarkTheme ? "#2E3440" : "#D1D5DB";
        string gridBorder = "#CBD5E1";
        string hdrBg = "#F1F5F9";
        string hdrFg = "#475569";
        string topFg = isDarkTheme ? "#CBD5E1" : "#475569";
        string cellBg = "#FFFFFF";
        string cellFg = "#111827";

        sb.Append($$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            *{box-sizing:border-box}
            body{margin:0;font-family:'Segoe UI',sans-serif;font-size:12px;background:{{pageBg}};color:{{cellFg}};display:flex;flex-direction:column;height:100vh;overflow:hidden}
            .topbar{display:flex;align-items:center;justify-content:space-between;padding:8px 12px;background:{{barBg}};border-bottom:1px solid {{border}};gap:8px}
            .tabs{display:flex;gap:4px;overflow-x:auto}
            .tab{padding:5px 11px;border-radius:6px;border:1px solid {{border}};background:transparent;color:{{topFg}};cursor:pointer;font-size:11.5px;white-space:nowrap}
            .tab.active{background:#107C41;color:#fff;border-color:#107C41;font-weight:600}
            .badge{font-size:10.5px;color:{{topFg}};white-space:nowrap}
            .grid-wrap{flex:1;overflow:auto;padding:8px}
            table{border-collapse:collapse;table-layout:fixed;background:{{cellBg}};color:{{cellFg}};font-size:12px;box-shadow:0 2px 10px rgba(0,0,0,.12)}
            th,td{border:1px solid {{gridBorder}};padding:3px 6px;min-height:22px;height:22px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;position:relative}
            td.overflow-cell{overflow:visible;z-index:2}
            td.wrap-cell{white-space:pre-wrap;word-break:break-word;height:auto;line-height:1.35}
            th{background:{{hdrBg}};color:{{hdrFg}};font-weight:600;position:sticky;top:0;z-index:4;text-align:center}
            td.row-hdr{background:{{hdrBg}};color:{{hdrFg}};font-weight:600;text-align:center;position:sticky;left:0;z-index:3;width:36px}
            .cell-img{position:absolute;top:2px;left:2px;pointer-events:none;z-index:2;object-fit:contain}
            .sheet-note{margin-top:8px;font-size:11px;color:{{topFg}};font-style:italic}
            mark{background:#FACC15;color:#111;padding:0 2px;border-radius:2px}
            .sheet-pane{display:none}.sheet-pane.active{display:block}
            </style></head><body>
            <div class="topbar">
              <div class="tabs">
            """);

        for (int i = 0; i < sheets.Count; i++)
        {
            string active = i == 0 ? " active" : "";
            sb.Append($"<button class=\"tab{active}\" onclick=\"showSheet({i},this)\">{WebUtility.HtmlEncode(sheets[i].Name)}</button>");
        }
        sb.Append($"</div><span class=\"badge\">Preview Instan • {WebUtility.HtmlEncode(fileName)}</span></div><div class=\"grid-wrap\">");

        for (int i = 0; i < sheets.Count; i++)
        {
            var sheet = sheets[i];
            string active = i == 0 ? " active" : "";
            sb.Append($"<div class=\"sheet-pane{active}\" id=\"sheet-{i}\"><table><colgroup><col style=\"width:36px\"/>");
            for (int c = 0; c < sheet.MaxCol; c++)
            {
                if (sheet.HiddenCols.Contains(c))
                {
                    sb.Append("<col style=\"width:0px;display:none\"/>");
                    continue;
                }
                int px = sheet.ColWidths.TryGetValue(c, out double w)
                    ? Math.Clamp((int)Math.Round(w * 7.5), 32, 420)
                    : 88;
                sb.Append($"<col style=\"width:{px}px\"/>");
            }
            sb.Append("</colgroup><thead><tr><th></th>");
            for (int c = 0; c < sheet.MaxCol; c++)
            {
                string colHidden = sheet.HiddenCols.Contains(c) ? " style=\"display:none\"" : "";
                sb.Append($"<th{colHidden}>{GetExcelColumnLetter(c)}</th>");
            }
            sb.Append("</tr></thead><tbody>");

            var grid = new Dictionary<(int Row, int Col), ExcelCellData>();
            foreach (var cell in sheet.Cells)
                grid[(cell.Row, cell.Col)] = cell;

            var mergeLookup = new Dictionary<(int Row, int Col), (int RowSpan, int ColSpan)>();
            var covered = new HashSet<(int Row, int Col)>();
            foreach (var m in sheet.Merges)
            {
                int rSpan = Math.Min(sheet.MaxRow, m.EndRow) - m.StartRow + 1;
                int cSpan = Math.Min(sheet.MaxCol - 1, m.EndCol) - m.StartCol + 1;
                if (rSpan < 1 || cSpan < 1) continue;
                mergeLookup[(m.StartRow, m.StartCol)] = (rSpan, cSpan);
                for (int r = m.StartRow; r < m.StartRow + rSpan; r++)
                {
                    for (int c = m.StartCol; c < m.StartCol + cSpan; c++)
                    {
                        if (r != m.StartRow || c != m.StartCol)
                            covered.Add((r, c));
                    }
                }
            }

            var imagesByCell = sheet.Images
                .GroupBy(img => (img.Row, img.Col))
                .ToDictionary(g => g.Key, g => g.ToList());

            int ResolveEffectiveStyleIdx(int r, int c, ExcelCellData? cell)
            {
                if (cell != null && cell.StyleIdx >= 0) return cell.StyleIdx;
                if (sheet.RowStyles.TryGetValue(r, out int rs) && rs > 0) return rs;
                if (sheet.ColStyles.TryGetValue(c, out int cs) && cs > 0) return cs;
                return 0;
            }

            for (int r = 1; r <= sheet.MaxRow; r++)
            {
                if (sheet.HiddenRows.Contains(r)) continue;
                sb.Append($"<tr><td class=\"row-hdr\">{r}</td>");
                for (int c = 0; c < sheet.MaxCol; c++)
                {
                    if (covered.Contains((r, c))) continue;

                    bool colHidden = sheet.HiddenCols.Contains(c);
                    string spanAttrs = string.Empty;
                    int colSpan = 1;
                    if (mergeLookup.TryGetValue((r, c), out var span))
                    {
                        if (span.RowSpan > 1) spanAttrs += $" rowspan=\"{span.RowSpan}\"";
                        if (span.ColSpan > 1) { spanAttrs += $" colspan=\"{span.ColSpan}\""; colSpan = span.ColSpan; }
                    }

                    string imgHtml = string.Empty;
                    if (imagesByCell.TryGetValue((r, c), out var cellImgs))
                    {
                        foreach (var img in cellImgs)
                            imgHtml += $"<img class=\"cell-img\" src=\"{img.DataUri}\" style=\"max-width:{img.MaxWidthPx}px;max-height:{img.MaxHeightPx}px\"/>";
                    }

                    grid.TryGetValue((r, c), out var cell);
                    int effectiveStyleIdx = ResolveEffectiveStyleIdx(r, c, cell);
                    var resolvedStyle = (effectiveStyleIdx >= 0 && effectiveStyleIdx < styles.Count) ? styles[effectiveStyleIdx] : null;
                    string display = cell != null ? ResolveExcelCellDisplay(cell, effectiveStyleIdx, styles, sstMap) : string.Empty;

                    // Apply table style fallback & conditional formatting overlay
                    var tableOverlay = ResolveTableCellOverlay(sheet.Tables, r, c);
                    var cfOverlay = ResolveConditionalFormatOverlay(sheet.CfRules, dxfs, r, c, cell, display);

                    string styleAttr = BuildExcelCellCss(resolvedStyle, tableOverlay, cfOverlay, colHidden);

                    if (cell == null && string.IsNullOrEmpty(styleAttr) && string.IsNullOrEmpty(imgHtml))
                    {
                        sb.Append($"<td{spanAttrs}></td>");
                        continue;
                    }

                    bool wrap = resolvedStyle?.WrapText == true || display.Contains('\n');
                    bool rightNeighborAllowsOverflow = false;
                    if (!wrap && !string.IsNullOrEmpty(display) && c + colSpan < sheet.MaxCol)
                    {
                        int nextCol = c + colSpan;
                        bool rightHasValue = grid.TryGetValue((r, nextCol), out var rightCell) && !string.IsNullOrEmpty(rightCell.RawValue);
                        int rightStyleIdx = ResolveEffectiveStyleIdx(r, nextCol, rightCell);
                        var rightStyle = (rightStyleIdx >= 0 && rightStyleIdx < styles.Count) ? styles[rightStyleIdx] : null;
                        bool rightHasFillOrLeftBorder = !string.IsNullOrEmpty(rightStyle?.BgHex) || rightStyle?.Borders?.Left != null;
                        rightNeighborAllowsOverflow = !rightHasValue && !rightHasFillOrLeftBorder;
                    }

                    string clsAttr = wrap ? " class=\"wrap-cell\""
                        : rightNeighborAllowsOverflow ? " class=\"overflow-cell\""
                        : string.Empty;
                    string encoded = ApplyHighlight(WebUtility.HtmlEncode(display).Replace("\n", "<br/>"), highlightQuery);
                    sb.Append($"<td{spanAttrs}{clsAttr}{styleAttr} title=\"{WebUtility.HtmlEncode(display)}\">{imgHtml}{encoded}</td>");
                }
                sb.Append("</tr>");
            }
            sb.Append("</tbody></table>");
            if (sheet.TruncatedRows || sheet.TruncatedCols)
            {
                var parts = new List<string>();
                if (sheet.TruncatedRows) parts.Add($"baris > {MaxExcelRows}");
                if (sheet.TruncatedCols) parts.Add($"kolom > {MaxExcelCols}");
                sb.Append($"<div class=\"sheet-note\">… Preview instan dibatasi ({string.Join(", ", parts)}). Tampilan penuh dimuat otomatis atau tekan Enter untuk membuka Excel.</div>");
            }
            sb.Append("</div>");
        }

        sb.Append("""
            </div>
            <script>
            function showSheet(idx, btn){
              document.querySelectorAll('.sheet-pane').forEach(p=>p.classList.remove('active'));
              document.querySelectorAll('.tab').forEach(t=>t.classList.remove('active'));
              document.getElementById('sheet-'+idx).classList.add('active');
              btn.classList.add('active');
            }
            </script></body></html>
            """);
        return sb.ToString();
    }

    private static string ResolveExcelCellDisplay(ExcelCellData cell, int styleIdx, List<ExcelCellStyle> styles, Dictionary<int, string> sstMap)
    {
        string raw = cell.RawValue;
        if (cell.Type == "s" && int.TryParse(raw, out int idx) && sstMap.TryGetValue(idx, out string? sst))
            return sst;
        if (cell.Type == "b")
            return raw == "1" ? "TRUE" : "FALSE";
        if (cell.Type == "d" && DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var isoDt))
            return isoDt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        if (styleIdx >= 0 && styleIdx < styles.Count &&
            double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double num))
        {
            var st = styles[styleIdx];
            if (IsExcelDateFormat(st.NumFmtId, st.FormatCode) && num >= 1 && num <= 2958465)
            {
                try
                {
                    var dt = DateTime.FromOADate(num);
                    if (st.FormatCode?.Contains("mmm", StringComparison.OrdinalIgnoreCase) == true || st.NumFmtId is 15 or 16 or 17)
                        return dt.ToString("dd-MMM-yy", CultureInfo.CurrentCulture);
                    return dt.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                }
                catch { }
            }
            if (st.NumFmtId is 9 or 10 || (st.FormatCode?.Contains('%') == true))
            {
                string fmt = st.NumFmtId == 10 || st.FormatCode?.Contains("0.00") == true ? "0.00" : "0.##";
                return (num * 100.0).ToString(fmt, CultureInfo.InvariantCulture) + "%";
            }
            if (st.NumFmtId is 2 or 4)
                return num.ToString(st.NumFmtId == 4 ? "#,##0.00" : "0.00", CultureInfo.CurrentCulture);
            if (st.NumFmtId is 3 or 37 or 38 or 39 or 40 or 41 or 42 or 43 or 44 ||
                (st.FormatCode != null && (st.FormatCode.Contains("#,##0") || st.FormatCode.Contains("#.##0") || st.FormatCode.Contains("0,000"))))
            {
                if (Math.Abs(num) < 1e-9 && st.FormatCode?.Contains("\"-\"") == true)
                    return "-";
                bool twoDecimals = st.NumFmtId is 40 or 42 or 44 ||
                                   (st.FormatCode?.Contains(".00") == true);
                return num.ToString(twoDecimals ? "#,##0.00" : "#,##0.##", CultureInfo.CurrentCulture);
            }
        }
        return raw;
    }

    private static bool IsExcelDateFormat(int numFmtId, string? code)
    {
        if (numFmtId is >= 14 and <= 22 or >= 45 and <= 47) return true;
        if (string.IsNullOrWhiteSpace(code)) return false;
        string low = Regex.Replace(code.ToLowerInvariant(), "\"[^\"]*\"|\\[[^\\]]*\\]", "");
        return low.Contains('y') && (low.Contains('m') || low.Contains('d'));
    }

    private static string BuildExcelCellCss(ExcelCellStyle? st, (string? BgHex, string? FgHex, bool Bold)? tableOverlay, ExcelCellStyle? cfOverlay, bool colHidden)
    {
        var css = new List<string>();
        if (colHidden) css.Add("display:none");

        string? bg = cfOverlay?.BgHex ?? st?.BgHex ?? tableOverlay?.BgHex;
        string? fg = cfOverlay?.FgHex ?? st?.FgHex ?? tableOverlay?.FgHex;
        bool bold = (cfOverlay?.Bold ?? false) || (st?.Bold ?? false) || (tableOverlay?.Bold ?? false);
        bool italic = (cfOverlay?.Italic ?? false) || (st?.Italic ?? false);
        bool underline = (cfOverlay?.Underline ?? false) || (st?.Underline ?? false);

        if (!string.IsNullOrEmpty(bg))
        {
            css.Add($"background:{bg}");
            if (string.IsNullOrEmpty(fg))
                css.Add(IsLightColor(bg) ? "color:#111827" : "color:#F9FAFB");
        }
        if (!string.IsNullOrEmpty(fg))
            css.Add($"color:{fg}");
        if (bold) css.Add("font-weight:700");
        if (italic) css.Add("font-style:italic");
        if (underline) css.Add("text-decoration:underline");
        if (!string.IsNullOrEmpty(st?.Align)) css.Add($"text-align:{st.Align}");
        if (!string.IsNullOrEmpty(st?.VAlign)) css.Add($"vertical-align:{st.VAlign}");
        if (st?.Borders != null)
        {
            if (st.Borders.Top != null) css.Add($"border-top:{st.Borders.Top}");
            if (st.Borders.Right != null) css.Add($"border-right:{st.Borders.Right}");
            if (st.Borders.Bottom != null) css.Add($"border-bottom:{st.Borders.Bottom}");
            if (st.Borders.Left != null) css.Add($"border-left:{st.Borders.Left}");
        }
        return css.Count == 0 ? string.Empty : $" style=\"{string.Join(';', css)}\"";
    }

    private static bool TryParseMergeRange(string? refText, out ExcelMergeRange range)
    {
        range = default!;
        if (string.IsNullOrWhiteSpace(refText)) return false;
        var parts = refText.Split(':', 2);
        if (parts.Length == 1)
        {
            if (!TryParseCellCoord(parts[0], out int r, out int c)) return false;
            range = new ExcelMergeRange(r, c, r, c);
            return true;
        }
        if (!TryParseCellCoord(parts[0], out int r1, out int c1) || !TryParseCellCoord(parts[1], out int r2, out int c2))
            return false;
        range = new ExcelMergeRange(Math.Min(r1, r2), Math.Min(c1, c2), Math.Max(r1, r2), Math.Max(c1, c2));
        return true;
    }

    private static bool TryParseCellCoord(string cellRef, out int row, out int col)
    {
        row = 0;
        col = ParseExcelColumnIndex(cellRef);
        if (col < 0) return false;
        int digitStart = 0;
        while (digitStart < cellRef.Length && char.IsLetter(cellRef[digitStart])) digitStart++;
        return int.TryParse(cellRef.AsSpan(digitStart), out row) && row >= 1;
    }

    private static List<ExcelTableRegion> ParseSheetTables(
        ZipArchive zip,
        Dictionary<string, string> sheetRels,
        List<string> tableRelIds,
        ref int maxRow,
        ref int maxCol)
    {
        var tables = new List<ExcelTableRegion>();
        foreach (string relId in tableRelIds)
        {
            if (!sheetRels.TryGetValue(relId, out string? tablePath)) continue;
            var doc = ReadXDoc(zip, tablePath);
            var root = doc?.Root;
            if (root == null) continue;
            if (!TryParseMergeRange((string?)root.Attribute("ref"), out var range)) continue;

            bool hasHeader = (string?)root.Attribute("headerRowCount") != "0";
            bool hasTotals = int.TryParse((string?)root.Attribute("totalsRowCount"), out int trc) && trc > 0;
            var styleEl = root.Elements().FirstOrDefault(e => e.Name.LocalName == "tableStyleInfo");
            string styleName = (string?)styleEl?.Attribute("name") ?? string.Empty;
            bool rowStripes = (string?)styleEl?.Attribute("showRowStripes") != "0";

            var (hdrBg, hdrFg, stripeBg) = ResolveTableStylePalette(styleName);
            tables.Add(new ExcelTableRegion(range.StartRow, range.StartCol, range.EndRow, range.EndCol, hasHeader, hasTotals, rowStripes, hdrBg, hdrFg, stripeBg));

            if (range.EndRow <= MaxExcelRows && range.EndRow > maxRow) maxRow = range.EndRow;
            int cappedCol = Math.Min(MaxExcelCols, range.EndCol + 1);
            if (cappedCol > maxCol) maxCol = cappedCol;
        }
        return tables;
    }

    private static (string HeaderBg, string HeaderFg, string StripeBg) ResolveTableStylePalette(string styleName)
    {
        string low = styleName.ToLowerInvariant();
        if (low.Contains("dark")) return ("#1E293B", "#FFFFFF", "#F1F5F9");
        if (low.Contains("light")) return ("#E2E8F0", "#0F172A", "#F8FAFC");
        if (low.Contains("medium3") || low.Contains("medium10")) return ("#B45309", "#FFFFFF", "#FEF3C7");
        if (low.Contains("medium4") || low.Contains("medium11")) return ("#475569", "#FFFFFF", "#F1F5F9");
        if (low.Contains("medium7") || low.Contains("medium14")) return ("#15803D", "#FFFFFF", "#DCFCE7");
        return ("#1D4ED8", "#FFFFFF", "#EFF6FF");
    }

    private static (string? BgHex, string? FgHex, bool Bold)? ResolveTableCellOverlay(List<ExcelTableRegion> tables, int row, int col)
    {
        foreach (var t in tables)
        {
            if (row < t.StartRow || row > t.EndRow || col < t.StartCol || col > t.EndCol) continue;
            if (t.HasHeader && row == t.StartRow) return (t.HeaderBg, t.HeaderFg, true);
            if (t.HasTotals && row == t.EndRow) return (t.StripeBg, null, true);
            int dataOffset = row - t.StartRow - (t.HasHeader ? 1 : 0);
            if (t.RowStripes && dataOffset >= 0 && (dataOffset % 2) == 1)
                return (t.StripeBg, null, false);
            return null;
        }
        return null;
    }

    private static void ParseConditionalFormattingBlock(string? sqref, XElement? cfRoot, List<ExcelCfRule> output)
    {
        if (string.IsNullOrWhiteSpace(sqref) || cfRoot == null) return;
        var ranges = new List<ExcelMergeRange>();
        foreach (var part in sqref.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (TryParseMergeRange(part, out var mr) && mr.StartRow <= MaxExcelRows && mr.StartCol < MaxExcelCols)
                ranges.Add(mr);
        }
        if (ranges.Count == 0) return;

        foreach (var rule in cfRoot.Elements().Where(e => e.Name.LocalName == "cfRule"))
        {
            if (!int.TryParse((string?)rule.Attribute("dxfId"), out int dxfId) || dxfId < 0) continue;
            string type = (string?)rule.Attribute("type") ?? string.Empty;
            string? op = (string?)rule.Attribute("operator");
            string? text = (string?)rule.Attribute("text");
            int priority = int.TryParse((string?)rule.Attribute("priority"), out int pr) ? pr : int.MaxValue;
            var formulas = rule.Elements().Where(e => e.Name.LocalName == "formula").Select(e => e.Value).ToList();
            string? f1 = formulas.Count > 0 ? formulas[0] : null;
            string? f2 = formulas.Count > 1 ? formulas[1] : null;

            foreach (var mr in ranges)
                output.Add(new ExcelCfRule(mr.StartRow, mr.StartCol, mr.EndRow, mr.EndCol, type, op, f1, f2, text, dxfId, priority));
        }
    }

    private static ExcelCellStyle? ResolveConditionalFormatOverlay(
        List<ExcelCfRule> rules,
        List<ExcelCellStyle> dxfs,
        int row,
        int col,
        ExcelCellData? cell,
        string display)
    {
        if (rules.Count == 0 || dxfs.Count == 0 || cell == null) return null;
        ExcelCfRule? best = null;
        foreach (var rule in rules)
        {
            if (row < rule.StartRow || row > rule.EndRow || col < rule.StartCol || col > rule.EndCol) continue;
            if (rule.DxfId < 0 || rule.DxfId >= dxfs.Count) continue;
            if (best != null && rule.Priority >= best.Priority) continue;

            bool matches = rule.Type switch
            {
                "cellIs" => EvaluateCellIsRule(rule.Op, rule.F1, rule.F2, cell.RawValue, display),
                "containsText" => !string.IsNullOrEmpty(rule.Text) && display.Contains(rule.Text, StringComparison.OrdinalIgnoreCase),
                "notContainsText" => !string.IsNullOrEmpty(rule.Text) && !display.Contains(rule.Text, StringComparison.OrdinalIgnoreCase),
                "beginsWith" => !string.IsNullOrEmpty(rule.Text) && display.StartsWith(rule.Text, StringComparison.OrdinalIgnoreCase),
                "endsWith" => !string.IsNullOrEmpty(rule.Text) && display.EndsWith(rule.Text, StringComparison.OrdinalIgnoreCase),
                "containsBlanks" => string.IsNullOrWhiteSpace(display),
                "notContainsBlanks" => !string.IsNullOrWhiteSpace(display),
                _ => false
            };

            if (matches) best = rule;
        }
        return best != null ? dxfs[best.DxfId] : null;
    }

    private static bool EvaluateCellIsRule(string? op, string? f1, string? f2, string raw, string display)
    {
        if (string.IsNullOrEmpty(op) || f1 == null) return false;
        string clean1 = f1.Trim().Trim('"');
        string clean2 = (f2 ?? string.Empty).Trim().Trim('"');

        if (double.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out double val) &&
            double.TryParse(clean1, NumberStyles.Any, CultureInfo.InvariantCulture, out double v1))
        {
            return op switch
            {
                "equal" => Math.Abs(val - v1) < 1e-9,
                "notEqual" => Math.Abs(val - v1) >= 1e-9,
                "greaterThan" => val > v1,
                "greaterThanOrEqual" => val >= v1,
                "lessThan" => val < v1,
                "lessThanOrEqual" => val <= v1,
                "between" => double.TryParse(clean2, NumberStyles.Any, CultureInfo.InvariantCulture, out double v2) && val >= Math.Min(v1, v2) && val <= Math.Max(v1, v2),
                "notBetween" => double.TryParse(clean2, NumberStyles.Any, CultureInfo.InvariantCulture, out double v2b) && (val < Math.Min(v1, v2b) || val > Math.Max(v1, v2b)),
                _ => false
            };
        }

        return op switch
        {
            "equal" => string.Equals(display, clean1, StringComparison.OrdinalIgnoreCase),
            "notEqual" => !string.Equals(display, clean1, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static List<ExcelAnchoredImage> ParseSheetDrawingImages(
        ZipArchive zip, string drawingPath, int maxRow, int maxCol, ref int imageBytesUsed)
    {
        var list = new List<ExcelAnchoredImage>();
        var doc = ReadXDoc(zip, drawingPath);
        if (doc == null) return list;
        var rels = ReadRelationships(zip, drawingPath);

        XNamespace xdr = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        foreach (var anchor in doc.Root?.Elements().Where(e => e.Name == xdr + "twoCellAnchor" || e.Name == xdr + "oneCellAnchor") ?? Enumerable.Empty<XElement>())
        {
            var from = anchor.Element(xdr + "from");
            if (from == null) continue;
            if (!int.TryParse(from.Element(xdr + "col")?.Value, out int col0) ||
                !int.TryParse(from.Element(xdr + "row")?.Value, out int row0))
                continue;

            int row1 = row0 + 1;
            if (row1 < 1 || row1 > maxRow || col0 < 0 || col0 >= maxCol) continue;

            var blip = anchor.Descendants(a + "blip").FirstOrDefault();
            string? embedId = (string?)blip?.Attribute(r + "embed");
            if (string.IsNullOrEmpty(embedId) || !rels.TryGetValue(embedId, out string? mediaPath)) continue;

            string? dataUri = TryReadZipImageDataUri(zip, mediaPath, ref imageBytesUsed);
            if (dataUri == null) continue;

            int widthPx = 180;
            int heightPx = 64;
            var ext = anchor.Descendants(a + "ext").FirstOrDefault();
            if (long.TryParse((string?)ext?.Attribute("cx"), out long cx) && cx > 0)
                widthPx = Math.Clamp((int)Math.Round(cx / 9525.0), 32, 280);
            if (long.TryParse((string?)ext?.Attribute("cy"), out long cy) && cy > 0)
                heightPx = Math.Clamp((int)Math.Round(cy / 9525.0), 24, 110);

            list.Add(new ExcelAnchoredImage(row1, col0, dataUri, widthPx, heightPx));
        }

        return list;
    }

    private static Dictionary<int, string> ReadNeededSharedStrings(ZipArchive zip, HashSet<int> needed, int maxNeeded)
    {
        var map = new Dictionary<int, string>();
        if (needed.Count == 0 || maxNeeded < 0) return map;
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry == null) return map;

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        int idx = 0;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
            {
                if (needed.Contains(idx))
                {
                    using var sub = reader.ReadSubtree();
                    var sb = new StringBuilder();
                    while (sub.Read())
                    {
                        if (sub.NodeType != XmlNodeType.Element) continue;
                        if (sub.LocalName == "rPh")
                        {
                            sub.Skip();
                            continue;
                        }
                        if (sub.LocalName == "t")
                            sb.Append(sub.ReadElementContentAsString());
                    }
                    map[idx] = sb.ToString();
                }
                if (idx >= maxNeeded) break;
                idx++;
            }
        }
        return map;
    }

    private static List<(string Name, string EntryPath)> ParseWorkbookSheets(ZipArchive zip)
    {
        var visible = new List<(string, string)>();
        var hidden = new List<(string, string)>();
        var wb = ReadXDoc(zip, "xl/workbook.xml");
        if (wb == null) return visible;
        var rels = ReadRelationships(zip, "xl/workbook.xml");

        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        foreach (var sheet in wb.Descendants(s + "sheet"))
        {
            string name = (string?)sheet.Attribute("name") ?? "Sheet";
            string? state = (string?)sheet.Attribute("state");
            string relId = (string?)sheet.Attribute(r + "id") ?? string.Empty;
            if (rels.TryGetValue(relId, out string? target))
            {
                if (state is "hidden" or "veryHidden")
                    hidden.Add((name, target));
                else
                    visible.Add((name, target));
            }
        }
        return visible.Count > 0 ? visible : hidden;
    }

    private static (List<ExcelCellStyle> CellXfs, List<ExcelCellStyle> Dxfs) ParseExcelStyles(ZipArchive zip, string[] themeColors)
    {
        var list = new List<ExcelCellStyle>();
        var dxfs = new List<ExcelCellStyle>();
        var xdoc = ReadXDoc(zip, "xl/styles.xml");
        if (xdoc == null) return (list, dxfs);

        XNamespace s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

        var numFmts = new Dictionary<int, string>();
        foreach (var nf in xdoc.Descendants(s + "numFmt"))
        {
            if (int.TryParse((string?)nf.Attribute("numFmtId"), out int id))
                numFmts[id] = (string?)nf.Attribute("formatCode") ?? string.Empty;
        }

        static (bool Bold, bool Italic, bool Underline, string? Color) ParseFont(XElement f, XNamespace ns, string[] tc) => (
            Bold: f.Element(ns + "b") != null && (string?)f.Element(ns + "b")?.Attribute("val") != "0",
            Italic: f.Element(ns + "i") != null && (string?)f.Element(ns + "i")?.Attribute("val") != "0",
            Underline: f.Element(ns + "u") != null && (string?)f.Element(ns + "u")?.Attribute("val") != "none",
            Color: ResolveXlsxColor(f.Element(ns + "color"), tc, isFill: false)
        );

        static string? ParseFill(XElement fl, XNamespace ns, string[] tc)
        {
            var pf = fl.Element(ns + "patternFill");
            if (pf != null)
            {
                string? pt = (string?)pf.Attribute("patternType");
                if (pt is null or "none" or "gray125" or "gray0625") return null;
                return ResolveXlsxColor(pf.Element(ns + "fgColor"), tc, isFill: true)
                    ?? ResolveXlsxColor(pf.Element(ns + "bgColor"), tc, isFill: true);
            }
            var gf = fl.Element(ns + "gradientFill");
            if (gf != null)
            {
                var stopColor = gf.Elements(ns + "stop").FirstOrDefault()?.Element(ns + "color");
                return ResolveXlsxColor(stopColor, tc, isFill: true);
            }
            return null;
        }

        static ExcelBorderCss ParseBorder(XElement b, XNamespace ns, string[] tc) => new(
            ParseBorderSide(b.Element(ns + "top"), tc),
            ParseBorderSide(b.Element(ns + "right"), tc),
            ParseBorderSide(b.Element(ns + "bottom"), tc),
            ParseBorderSide(b.Element(ns + "left"), tc)
        );

        var fonts = xdoc.Descendants(s + "fonts").Elements(s + "font").Select(f => ParseFont(f, s, themeColors)).ToList();
        var fills = xdoc.Descendants(s + "fills").Elements(s + "fill").Select(fl => ParseFill(fl, s, themeColors)).ToList();
        var borders = xdoc.Descendants(s + "borders").Elements(s + "border").Select(b => ParseBorder(b, s, themeColors)).ToList();

        var baseStyleXfs = new List<(int FontId, int FillId, int BorderId, int NumFmtId, string? Align, string? VAlign, bool Wrap)>();
        foreach (var bxf in xdoc.Descendants(s + "cellStyleXfs").Elements(s + "xf"))
        {
            int fId = int.TryParse((string?)bxf.Attribute("fontId"), out int fi) ? fi : -1;
            int flId = int.TryParse((string?)bxf.Attribute("fillId"), out int fli) ? fli : -1;
            int bId = int.TryParse((string?)bxf.Attribute("borderId"), out int bi) ? bi : -1;
            int nfId = int.TryParse((string?)bxf.Attribute("numFmtId"), out int nfi) ? nfi : 0;
            var alEl = bxf.Element(s + "alignment");
            string? align = ParseHorizontalAlign((string?)alEl?.Attribute("horizontal"));
            string? vAlign = ParseVerticalAlign((string?)alEl?.Attribute("vertical"));
            bool wrap = (string?)alEl?.Attribute("wrapText") == "1";
            baseStyleXfs.Add((fId, flId, bId, nfId, align, vAlign, wrap));
        }

        foreach (var xf in xdoc.Descendants(s + "cellXfs").Elements(s + "xf"))
        {
            int xfId = int.TryParse((string?)xf.Attribute("xfId"), out int xfi) ? xfi : -1;
            var baseXf = xfId >= 0 && xfId < baseStyleXfs.Count ? baseStyleXfs[xfId] : (-1, -1, -1, 0, (string?)null, (string?)null, false);

            bool hasFontAttr = int.TryParse((string?)xf.Attribute("fontId"), out int fId);
            bool hasFillAttr = int.TryParse((string?)xf.Attribute("fillId"), out int flId);
            bool hasBorderAttr = int.TryParse((string?)xf.Attribute("borderId"), out int bId);
            bool hasFmtAttr = int.TryParse((string?)xf.Attribute("numFmtId"), out int nfId);

            bool applyFont = (string?)xf.Attribute("applyFont") != "0";
            bool applyFill = (string?)xf.Attribute("applyFill") != "0";
            bool applyBorder = (string?)xf.Attribute("applyBorder") != "0";
            bool applyFmt = (string?)xf.Attribute("applyNumberFormat") != "0";

            int fontId = applyFont && hasFontAttr ? fId : baseXf.Item1;
            int fillId = applyFill && hasFillAttr ? flId : baseXf.Item2;
            int borderId = applyBorder && hasBorderAttr ? bId : baseXf.Item3;
            int fmtId = applyFmt && hasFmtAttr ? nfId : baseXf.Item4;

            var alEl = xf.Element(s + "alignment");
            string? align = ParseHorizontalAlign((string?)alEl?.Attribute("horizontal")) ?? baseXf.Item5;
            string? vAlign = ParseVerticalAlign((string?)alEl?.Attribute("vertical")) ?? baseXf.Item6;
            bool wrap = (string?)alEl?.Attribute("wrapText") == "1" || (alEl == null && baseXf.Item7);

            var font = fontId >= 0 && fontId < fonts.Count ? fonts[fontId] : default;
            string? bg = fillId >= 0 && fillId < fills.Count ? fills[fillId] : null;
            var border = borderId >= 0 && borderId < borders.Count ? borders[borderId] : null;
            numFmts.TryGetValue(fmtId, out string? fmtCode);

            list.Add(new ExcelCellStyle(bg, font.Color, font.Bold, font.Italic, font.Underline, align, vAlign, wrap, fmtId, fmtCode, border));
        }

        foreach (var dxf in xdoc.Descendants(s + "dxfs").Elements(s + "dxf"))
        {
            var fEl = dxf.Element(s + "font");
            var flEl = dxf.Element(s + "fill");
            var bEl = dxf.Element(s + "border");
            var font = fEl != null ? ParseFont(fEl, s, themeColors) : default;
            string? bg = flEl != null ? ParseFill(flEl, s, themeColors) : null;
            var border = bEl != null ? ParseBorder(bEl, s, themeColors) : null;
            dxfs.Add(new ExcelCellStyle(bg, font.Color, font.Bold, font.Italic, font.Underline, null, null, false, 0, null, border));
        }

        return (list, dxfs);
    }

    private static string? ParseHorizontalAlign(string? raw) => raw switch
    {
        "center" or "centerContinuous" => "center",
        "right" => "right",
        "left" => "left",
        "justify" => "justify",
        _ => null
    };

    private static string? ParseVerticalAlign(string? raw) => raw switch
    {
        "top" => "top",
        "center" => "middle",
        "bottom" => "bottom",
        _ => null
    };

    private static string? ParseBorderSide(XElement? side, string[] themeColors)
    {
        string? st = (string?)side?.Attribute("style");
        if (string.IsNullOrEmpty(st) || st == "none") return null;
        string width = st switch
        {
            "medium" or "mediumDashed" or "mediumDashDot" => "1.5px",
            "thick" => "2px",
            _ => "1px"
        };
        string line = st.Contains("dash", StringComparison.OrdinalIgnoreCase) ? "dashed"
            : st.Contains("dot", StringComparison.OrdinalIgnoreCase) ? "dotted"
            : st == "double" ? "double"
            : "solid";
        string color = ResolveXlsxColor(side?.Element(side.Name.Namespace + "color"), themeColors, isFill: false) ?? "#1F2937";
        return $"{width} {line} {color}";
    }

    private static string[] ParseThemeColors(ZipArchive zip)
    {
        // Standard Office fallback theme colors (dk1, lt1, dk2, lt2, accent1..6, hlink, folHlink)
        string[] colors = { "#000000", "#FFFFFF", "#44546A", "#E7E6E6", "#4472C4", "#ED7D31", "#A5A5A5", "#FFC000", "#5B9BD5", "#70AD47", "#0563C1", "#954F72" };
        var themeDoc = ReadXDoc(zip, "xl/theme/theme1.xml") ?? ReadXDoc(zip, "ppt/theme/theme1.xml") ?? ReadXDoc(zip, "word/theme/theme1.xml");
        if (themeDoc == null) return colors;

        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var clrScheme = themeDoc.Descendants(a + "clrScheme").FirstOrDefault();
        if (clrScheme == null) return colors;

        string[] slotNames = { "dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" };
        for (int i = 0; i < slotNames.Length; i++)
        {
            var slot = clrScheme.Element(a + slotNames[i]);
            if (slot == null) continue;
            string? val = (string?)slot.Element(a + "srgbClr")?.Attribute("val")
                       ?? (string?)slot.Element(a + "sysClr")?.Attribute("lastClr");
            if (!string.IsNullOrWhiteSpace(val) && val.Length == 6)
                colors[i] = "#" + val;
        }
        return colors;
    }

    private static readonly string[] IndexedExcelPalette =
    {
        "#000000", "#FFFFFF", "#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#FF00FF", "#00FFFF",
        "#000000", "#FFFFFF", "#FF0000", "#00FF00", "#0000FF", "#FFFF00", "#FF00FF", "#00FFFF",
        "#800000", "#008000", "#000080", "#808000", "#800080", "#008080", "#C0C0C0", "#808080",
        "#9999FF", "#993366", "#FFFFCC", "#CCFFFF", "#660066", "#FF8080", "#0066CC", "#CCCCFF",
        "#000080", "#FF00FF", "#FFFF00", "#00FFFF", "#800080", "#800000", "#008080", "#0000FF",
        "#00CCFF", "#CCFFFF", "#CCFFCC", "#FFFF99", "#99CCFF", "#FF99CC", "#CC99FF", "#FFCC99",
        "#3366FF", "#33CCCC", "#99CC00", "#FFCC00", "#FF9900", "#FF6600", "#666699", "#969696",
        "#003366", "#339966", "#003300", "#333300", "#993300", "#993366", "#333399", "#333333"
    };

    private static string? ResolveXlsxColor(XElement? el, string[] themeColors, bool isFill)
    {
        if (el == null) return null;
        if ((string?)el.Attribute("auto") == "1") return null;

        string? rgb = (string?)el.Attribute("rgb");
        if (!string.IsNullOrWhiteSpace(rgb))
        {
            if (rgb.Length == 8)
            {
                // Alpha = 00 means transparent / no explicit fill color (never convert 00000000 to #000000 black!)
                if (rgb.StartsWith("00", StringComparison.OrdinalIgnoreCase)) return null;
                return "#" + rgb[2..];
            }
            if (rgb.Length == 6) return "#" + rgb;
        }
        if (int.TryParse((string?)el.Attribute("theme"), out int themeIdx) && themeIdx >= 0 && themeIdx < themeColors.Length)
        {
            // SpreadsheetML xl/styles.xml swaps theme indices 0<->1 (lt1/dk1) and 2<->3 (lt2/dk2) relative to a:clrScheme.
            int mappedIdx = themeIdx switch { 0 => 1, 1 => 0, 2 => 3, 3 => 2, _ => themeIdx };
            string baseHex = themeColors[mappedIdx];
            if (double.TryParse((string?)el.Attribute("tint"), NumberStyles.Float, CultureInfo.InvariantCulture, out double tint) && Math.Abs(tint) > 0.005)
                return ApplyTint(baseHex, tint);
            return baseHex;
        }
        if (int.TryParse((string?)el.Attribute("indexed"), out int idx))
        {
            if (idx == 64) return isFill ? null : "#000000";
            if (idx == 65) return "#FFFFFF";
            if (idx >= 0 && idx < IndexedExcelPalette.Length) return IndexedExcelPalette[idx];
        }
        return null;
    }

    #endregion

    #region Word (.docx)

    private static string RenderDocx(string filePath, bool isDarkTheme, string? highlightQuery)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var doc = ReadXDoc(zip, "word/document.xml");
        if (doc == null) return RenderFallbackInfo("Dokumen Word kosong", isDarkTheme);

        var rels = ReadRelationships(zip, "word/document.xml");
        var styleMap = ParseWordStyleSizes(zip);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        var body = doc.Root?.Element(w + "body");
        if (body == null) return RenderFallbackInfo("Isi dokumen tidak ditemukan", isDarkTheme);

        var bodyHtml = new StringBuilder();
        int blocks = 0;
        int imageBytesUsed = 0;
        bool truncated = false;

        foreach (var child in body.Elements())
        {
            if (++blocks > MaxWordBlocks) { truncated = true; break; }

            if (child.Name == w + "p")
            {
                bodyHtml.Append(RenderWordParagraph(child, w, a, r, zip, rels, styleMap, ref imageBytesUsed, highlightQuery));
            }
            else if (child.Name == w + "tbl")
            {
                bodyHtml.Append("<table class=\"doc-table\">");
                foreach (var tr in child.Elements(w + "tr"))
                {
                    bodyHtml.Append("<tr>");
                    foreach (var tc in tr.Elements(w + "tc"))
                    {
                        string? shd = (string?)tc.Element(w + "tcPr")?.Element(w + "shd")?.Attribute(w + "fill");
                        string bgCss = !string.IsNullOrEmpty(shd) && shd != "auto" && shd.Length == 6 ? $" style=\"background:#{shd}\"" : "";
                        bodyHtml.Append($"<td{bgCss}>");
                        foreach (var p in tc.Elements(w + "p"))
                            bodyHtml.Append(RenderWordParagraph(p, w, a, r, zip, rels, styleMap, ref imageBytesUsed, highlightQuery));
                        bodyHtml.Append("</td>");
                    }
                    bodyHtml.Append("</tr>");
                }
                bodyHtml.Append("</table>");
            }
        }

        if (truncated)
            bodyHtml.Append("<p class=\"truncated\">… Menampilkan awal dokumen untuk preview instan (gunakan Mode Finder atau Enter untuk dokumen penuh).</p>");

        string shellBg = isDarkTheme ? "#16191F" : "#E5E7EB";
        string headerFg = isDarkTheme ? "#94A3B8" : "#4B5563";
        return $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            *{box-sizing:border-box}
            body{margin:0;padding:14px;background:{{shellBg}};font-family:'Segoe UI',Calibri,sans-serif}
            .hdr{font-size:11px;color:{{headerFg}};margin:0 auto 10px;max-width:740px;display:flex;justify-content:space-between}
            .paper{max-width:740px;margin:0 auto;background:#fff;color:#1F2937;padding:34px 40px;border-radius:6px;box-shadow:0 4px 18px rgba(0,0,0,.18);line-height:1.55;font-size:13.5px}
            .paper p{margin:0 0 8px}
            .paper h1{font-size:21px;margin:14px 0 8px;color:#1E3A8A}
            .paper h2{font-size:17px;margin:12px 0 6px;color:#1D4ED8}
            .paper h3{font-size:14.5px;margin:10px 0 5px;color:#334155}
            .paper img{max-width:100%;height:auto;border-radius:4px;margin:6px 0}
            table.doc-table{width:100%;border-collapse:collapse;margin:10px 0;font-size:12.5px}
            table.doc-table td{border:1px solid #CBD5E1;padding:6px 8px;vertical-align:top}
            .bullet{padding-left:18px;position:relative}.bullet::before{content:"•";position:absolute;left:5px}
            .truncated{margin-top:16px;font-size:11.5px;color:#64748B;font-style:italic}
            mark{background:#FACC15;color:#111;padding:0 2px;border-radius:2px}
            </style></head><body>
            <div class="hdr"><span>Preview Instan Word</span><span>{{WebUtility.HtmlEncode(Path.GetFileName(filePath))}}</span></div>
            <div class="paper">{{bodyHtml}}</div>
            </body></html>
            """;
    }

    private static string RenderWordParagraph(
        XElement p, XNamespace w, XNamespace a, XNamespace r,
        ZipArchive zip, Dictionary<string, string> rels, Dictionary<string, string> styleMap,
        ref int imageBytesUsed, string? highlightQuery)
    {
        var pPr = p.Element(w + "pPr");
        string? styleId = (string?)pPr?.Element(w + "pStyle")?.Attribute(w + "val");
        string tag = "p";
        if (styleId != null && styleMap.TryGetValue(styleId, out string? mappedTag))
            tag = mappedTag;

        string? align = (string?)pPr?.Element(w + "jc")?.Attribute(w + "val") switch
        {
            "center" => "center",
            "right" or "end" => "right",
            "both" => "justify",
            _ => null
        };
        bool isList = pPr?.Element(w + "numPr") != null;
        string? pShd = (string?)pPr?.Element(w + "shd")?.Attribute(w + "fill");

        var styles = new List<string>();
        if (align != null) styles.Add($"text-align:{align}");
        if (!string.IsNullOrEmpty(pShd) && pShd != "auto" && pShd.Length == 6) styles.Add($"background:#{pShd};padding:4px 6px");
        string cls = isList && tag == "p" ? " class=\"bullet\"" : "";
        string styleAttr = styles.Count > 0 ? $" style=\"{string.Join(';', styles)}\"" : "";

        var inner = new StringBuilder();
        foreach (var node in p.Elements())
        {
            if (node.Name == w + "r")
            {
                var rPr = node.Element(w + "rPr");
                var rCss = new List<string>();
                if (rPr?.Element(w + "b") != null) rCss.Add("font-weight:700");
                if (rPr?.Element(w + "i") != null) rCss.Add("font-style:italic");
                if (rPr?.Element(w + "u") != null) rCss.Add("text-decoration:underline");
                if (rPr?.Element(w + "strike") != null) rCss.Add("text-decoration:line-through");

                string? color = (string?)rPr?.Element(w + "color")?.Attribute(w + "val");
                if (!string.IsNullOrEmpty(color) && color != "auto" && color.Length == 6)
                    rCss.Add($"color:#{color}");

                if (int.TryParse((string?)rPr?.Element(w + "sz")?.Attribute(w + "val"), out int halfPt) && halfPt > 0)
                    rCss.Add($"font-size:{(halfPt / 2.0):0.#}pt");

                string? hi = (string?)rPr?.Element(w + "highlight")?.Attribute(w + "val");
                if (!string.IsNullOrEmpty(hi) && hi != "none")
                    rCss.Add($"background:{WebUtility.HtmlEncode(hi)}");

                // Inline drawing / image
                foreach (var blip in node.Descendants(a + "blip"))
                {
                    string? embedId = (string?)blip.Attribute(r + "embed");
                    if (!string.IsNullOrEmpty(embedId) && rels.TryGetValue(embedId, out string? imgTarget))
                    {
                        string? dataUri = TryReadZipImageDataUri(zip, imgTarget, ref imageBytesUsed);
                        if (dataUri != null) inner.Append($"<img src=\"{dataUri}\"/>");
                    }
                }

                var runText = new StringBuilder();
                foreach (var rChild in node.Elements())
                {
                    if (rChild.Name == w + "t") runText.Append(rChild.Value);
                    else if (rChild.Name == w + "tab") runText.Append("    ");
                    else if (rChild.Name == w + "br" || rChild.Name == w + "cr") runText.Append('\n');
                }

                if (runText.Length > 0)
                {
                    string enc = ApplyHighlight(WebUtility.HtmlEncode(runText.ToString()).Replace("\n", "<br/>"), highlightQuery);
                    if (rCss.Count > 0) inner.Append($"<span style=\"{string.Join(';', rCss)}\">{enc}</span>");
                    else inner.Append(enc);
                }
            }
        }

        if (inner.Length == 0) return "<p>&nbsp;</p>";
        return $"<{tag}{cls}{styleAttr}>{inner}</{tag}>";
    }

    private static Dictionary<string, string> ParseWordStyleSizes(ZipArchive zip)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Title"] = "h1",
            ["Heading1"] = "h1",
            ["Heading2"] = "h2",
            ["Heading3"] = "h3"
        };
        var styles = ReadXDoc(zip, "word/styles.xml");
        if (styles == null) return map;
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        foreach (var st in styles.Descendants(w + "style"))
        {
            string? id = (string?)st.Attribute(w + "styleId");
            string? name = (string?)st.Element(w + "name")?.Attribute(w + "val");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
            if (name.Contains("heading 1", StringComparison.OrdinalIgnoreCase) || name.Equals("Title", StringComparison.OrdinalIgnoreCase)) map[id] = "h1";
            else if (name.Contains("heading 2", StringComparison.OrdinalIgnoreCase)) map[id] = "h2";
            else if (name.Contains("heading 3", StringComparison.OrdinalIgnoreCase)) map[id] = "h3";
        }
        return map;
    }

    #endregion

    #region PowerPoint (.pptx)

    private static string RenderPptx(string filePath, bool isDarkTheme, string? highlightQuery)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var pres = ReadXDoc(zip, "ppt/presentation.xml");
        if (pres == null) return RenderFallbackInfo("Presentasi PowerPoint kosong", isDarkTheme);

        var themeColors = ParseThemeColors(zip);
        var rels = ReadRelationships(zip, "ppt/presentation.xml");
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        XNamespace r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        var slideIds = pres.Descendants(p + "sldId").ToList();
        var cards = new StringBuilder();
        int imageBytesUsed = 0;
        int ordinal = 0;

        foreach (var id in slideIds.Take(MaxPptSlides))
        {
            ordinal++;
            string relId = (string?)id.Attribute(r + "id") ?? string.Empty;
            if (!rels.TryGetValue(relId, out string? slidePath)) continue;
            var slideDoc = ReadXDoc(zip, slidePath);
            if (slideDoc == null) continue;

            var slideRels = ReadRelationships(zip, slidePath);
            string? bgHex = ResolveDrawingColor(slideDoc.Descendants(p + "bg").Descendants(a + "solidFill").FirstOrDefault(), themeColors);
            string slideBg = bgHex ?? "#FFFFFF";
            string defaultInk = IsLightColor(slideBg) ? "#111827" : "#F8FAFC";

            var textBlocks = new StringBuilder();
            foreach (var sp in slideDoc.Descendants(p + "sp"))
            {
                bool isTitle = sp.Descendants(p + "ph").Any(ph =>
                    ((string?)ph.Attribute("type") ?? "").Contains("title", StringComparison.OrdinalIgnoreCase));

                foreach (var para in sp.Descendants(a + "p"))
                {
                    var line = new StringBuilder();
                    foreach (var run in para.Elements(a + "r"))
                    {
                        var rPr = run.Element(a + "rPr");
                        string? col = ResolveDrawingColor(rPr?.Element(a + "solidFill"), themeColors);
                        bool bold = (string?)rPr?.Attribute("b") == "1" || isTitle;
                        string? sz = int.TryParse((string?)rPr?.Attribute("sz"), out int hpt) && hpt > 0
                            ? $"{Math.Clamp(hpt / 100.0 * 0.85, 10, 26):0.#}px"
                            : (isTitle ? "20px" : "13.5px");
                        string txt = run.Element(a + "t")?.Value ?? string.Empty;
                        if (txt.Length == 0) continue;

                        string colorStyle = col != null ? $"color:{col};" : "";
                        string weight = bold ? "font-weight:700;" : "";
                        string enc = ApplyHighlight(WebUtility.HtmlEncode(txt), highlightQuery);
                        line.Append($"<span style=\"font-size:{sz};{weight}{colorStyle}\">{enc}</span>");
                    }
                    if (line.Length > 0)
                        textBlocks.Append($"<div class=\"slide-line{(isTitle ? " slide-title" : "")}\">{line}</div>");
                }
            }

            var imgs = new StringBuilder();
            foreach (var blip in slideDoc.Descendants(a + "blip"))
            {
                string? embedId = (string?)blip.Attribute(r + "embed");
                if (!string.IsNullOrEmpty(embedId) && slideRels.TryGetValue(embedId, out string? imgPath))
                {
                    string? dataUri = TryReadZipImageDataUri(zip, imgPath, ref imageBytesUsed);
                    if (dataUri != null) imgs.Append($"<img src=\"{dataUri}\"/>");
                }
            }

            cards.Append($"""
                <div class="slide-wrap">
                  <div class="slide-num">Slide {ordinal} / {slideIds.Count}</div>
                  <div class="slide-card" style="background:{slideBg};color:{defaultInk}">
                    {textBlocks}
                    {imgs}
                  </div>
                </div>
                """);
        }

        if (slideIds.Count > MaxPptSlides)
            cards.Append($"<div class=\"more\">… {slideIds.Count - MaxPptSlides} slide berikutnya tersedia saat tampilan Office asli selesai dimuat.</div>");

        string shellBg = isDarkTheme ? "#16191F" : "#E5E7EB";
        string muted = isDarkTheme ? "#94A3B8" : "#4B5563";
        return $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            *{box-sizing:border-box}
            body{margin:0;padding:14px;background:{{shellBg}};font-family:'Segoe UI',sans-serif}
            .hdr{font-size:11px;color:{{muted}};max-width:740px;margin:0 auto 10px;display:flex;justify-content:space-between}
            .slide-wrap{max-width:740px;margin:0 auto 16px}
            .slide-num{font-size:11px;color:{{muted}};margin-bottom:4px;font-weight:600}
            .slide-card{border-radius:8px;padding:24px 28px;min-height:220px;box-shadow:0 4px 16px rgba(0,0,0,.22);border:1px solid rgba(148,163,184,.25)}
            .slide-title{margin-bottom:10px}
            .slide-line{margin-bottom:5px;line-height:1.45}
            .slide-card img{max-width:100%;max-height:240px;object-fit:contain;margin-top:10px;border-radius:4px}
            .more{text-align:center;font-size:11.5px;color:{{muted}};padding:8px}
            mark{background:#FACC15;color:#111;padding:0 2px;border-radius:2px}
            </style></head><body>
            <div class="hdr"><span>Preview Instan PowerPoint</span><span>{{WebUtility.HtmlEncode(Path.GetFileName(filePath))}}</span></div>
            {{cards}}
            </body></html>
            """;
    }

    private static string? ResolveDrawingColor(XElement? solidFill, string[] themeColors)
    {
        if (solidFill == null) return null;
        XNamespace a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        string? srgb = (string?)solidFill.Element(a + "srgbClr")?.Attribute("val");
        if (!string.IsNullOrEmpty(srgb) && srgb.Length == 6) return "#" + srgb;

        string? scheme = (string?)solidFill.Element(a + "schemeClr")?.Attribute("val");
        return scheme switch
        {
            "dk1" or "tx1" => themeColors[0],
            "lt1" or "bg1" => themeColors[1],
            "dk2" or "tx2" => themeColors[2],
            "lt2" or "bg2" => themeColors[3],
            "accent1" => themeColors[4],
            "accent2" => themeColors[5],
            "accent3" => themeColors[6],
            "accent4" => themeColors[7],
            "accent5" => themeColors[8],
            "accent6" => themeColors[9],
            _ => null
        };
    }

    #endregion

    #region Shared Helpers

    private static string RenderPlainPaper(string fileName, string text, string kindLabel, bool isDarkTheme, string? highlightQuery)
    {
        string shellBg = isDarkTheme ? "#16191F" : "#E5E7EB";
        string muted = isDarkTheme ? "#94A3B8" : "#4B5563";
        string encoded = ApplyHighlight(WebUtility.HtmlEncode(text).Replace("\r\n", "\n").Replace("\n", "<br/>"), highlightQuery);
        return $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            body{margin:0;padding:14px;background:{{shellBg}};font-family:'Segoe UI',sans-serif}
            .hdr{font-size:11px;color:{{muted}};max-width:740px;margin:0 auto 10px;display:flex;justify-content:space-between}
            .paper{max-width:740px;margin:0 auto;background:#fff;color:#1F2937;padding:30px 36px;border-radius:6px;box-shadow:0 4px 18px rgba(0,0,0,.18);line-height:1.55;font-size:13px;white-space:normal;word-break:break-word}
            mark{background:#FACC15;color:#111;padding:0 2px;border-radius:2px}
            </style></head><body>
            <div class="hdr"><span>{{WebUtility.HtmlEncode(kindLabel)}}</span><span>{{WebUtility.HtmlEncode(fileName)}}</span></div>
            <div class="paper">{{encoded}}</div>
            </body></html>
            """;
    }

    private static string RenderFallbackInfo(string message, bool isDarkTheme)
    {
        string bg = isDarkTheme ? "#16191F" : "#F3F4F6";
        string fg = isDarkTheme ? "#94A3B8" : "#4B5563";
        return $"<!DOCTYPE html><html><body style='background:{bg};color:{fg};font-family:Segoe UI,sans-serif;padding:24px'>{WebUtility.HtmlEncode(message)}</body></html>";
    }

    private static string? TryReadZipImageDataUri(ZipArchive zip, string entryPath, ref int imageBytesUsed)
    {
        if (imageBytesUsed >= MaxEmbeddedImageBudgetBytes) return null;
        string ext = Path.GetExtension(entryPath).ToLowerInvariant();
        string? mime = ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            _ => null
        };
        if (mime == null) return null;

        var entry = zip.GetEntry(entryPath);
        if (entry == null || entry.Length <= 0 || entry.Length > MaxEmbeddedImageSourceBytes) return null;
        if (imageBytesUsed + entry.Length > MaxEmbeddedImageBudgetBytes * 2) return null;

        using var stream = entry.Open();
        using var mem = new MemoryStream((int)entry.Length);
        stream.CopyTo(mem);
        byte[] bytes = mem.ToArray();

        // Foto asli dari kamera bisa 1-3 MB per slide; HTML 1,2 MB membuat WebView2
        // lambat. Perkecil ke lebar 720 px JPEG 70% sebelum ditanam.
        if (DownscaleImage(bytes, mime) is { } scaled)
        {
            bytes = scaled.Data;
            mime = scaled.Mime;
        }

        if (imageBytesUsed + bytes.Length > MaxEmbeddedImageBudgetBytes) return null;
        imageBytesUsed += bytes.Length;
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    /// <summary>Perkecil gambar lebar > 720 px atau berkas > 220 KB menjadi JPEG.</summary>
    private static (byte[] Data, string Mime)? DownscaleImage(byte[] source, string mime)
    {
        try
        {
            using var input = new MemoryStream(source);
            using var image = System.Drawing.Image.FromStream(input, false, false);
            if (image.Width <= MaxEmbeddedImagePixelWidth && source.Length <= 220 * 1024) return null;

            int width = Math.Min(image.Width, MaxEmbeddedImagePixelWidth);
            int height = Math.Max(1, (int)Math.Round(image.Height * (width / (double)image.Width)));
            using var bitmap = new System.Drawing.Bitmap(width, height);
            using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.DrawImage(image, 0, 0, width, height);
            }

            using var output = new MemoryStream();
            var encoder = System.Drawing.Imaging.ImageCodecInfo
                .GetImageEncoders()
                .FirstOrDefault(codec => codec.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            if (encoder == null) return null;
            using var parameters = new System.Drawing.Imaging.EncoderParameters(1);
            parameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
            bitmap.Save(output, encoder, parameters);
            return (output.ToArray(), "image/jpeg");
        }
        catch
        {
            return null;
        }
    }

    private static string ApplyHighlight(string htmlEncodedText, string? highlightQuery)
    {
        if (string.IsNullOrWhiteSpace(highlightQuery)) return htmlEncodedText;
        string clean = highlightQuery.Trim().Trim('"');
        if (clean.Length < 2) return htmlEncodedText;

        try
        {
            string pattern = Regex.Escape(WebUtility.HtmlEncode(clean));
            return Regex.Replace(htmlEncodedText, pattern, m => $"<mark>{m.Value}</mark>", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50));
        }
        catch
        {
            return htmlEncodedText;
        }
    }

    private static XDocument? ReadXDoc(ZipArchive zip, string entryPath)
    {
        var entry = zip.GetEntry(entryPath);
        if (entry == null) return null;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        return XDocument.Load(reader);
    }

    private static Dictionary<string, string> ReadRelationships(ZipArchive zip, string source)
    {
        int slash = source.LastIndexOf('/');
        string folder = slash >= 0 ? source[..(slash + 1)] : string.Empty;
        string file = slash >= 0 ? source[(slash + 1)..] : source;
        var rels = ReadXDoc(zip, folder + "_rels/" + file + ".rels");
        if (rels?.Root == null) return new();

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in rels.Root.Elements())
        {
            if ((string?)e.Attribute("TargetMode") == "External") continue;
            string? id = (string?)e.Attribute("Id");
            string? target = (string?)e.Attribute("Target");
            if (id != null && target != null)
            {
                string resolved = new Uri(new Uri("https://package/" + source), target).AbsolutePath.TrimStart('/');
                dict[id] = resolved;
            }
        }
        return dict;
    }

    private static int ParseExcelColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return -1;
        int col = 0, letters = 0;
        for (int i = 0; i < cellRef.Length; i++)
        {
            char ch = char.ToUpperInvariant(cellRef[i]);
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); letters++; }
            else break;
        }
        return letters > 0 ? col - 1 : -1;
    }

    private static string GetExcelColumnLetter(int colIndex)
    {
        int div = colIndex + 1;
        string name = string.Empty;
        while (div > 0)
        {
            int mod = (div - 1) % 26;
            name = (char)('A' + mod) + name;
            div = (div - mod) / 26;
        }
        return name;
    }

    private static bool IsLightColor(string hex)
    {
        if (hex.Length != 7 || !int.TryParse(hex[1..3], NumberStyles.HexNumber, null, out int r)
            || !int.TryParse(hex[3..5], NumberStyles.HexNumber, null, out int g)
            || !int.TryParse(hex[5..7], NumberStyles.HexNumber, null, out int b))
            return true;
        return (0.299 * r + 0.587 * g + 0.114 * b) > 140;
    }

    private static string ApplyTint(string hex, double tint)
    {
        if (hex.Length != 7 || !int.TryParse(hex[1..3], NumberStyles.HexNumber, null, out int ri)
            || !int.TryParse(hex[3..5], NumberStyles.HexNumber, null, out int gi)
            || !int.TryParse(hex[5..7], NumberStyles.HexNumber, null, out int bi))
            return hex;

        // OOXML tint is applied in HLS space: tint < 0 scales L down; tint > 0 pushes L toward 1.0.
        double r = ri / 255.0, g = gi / 255.0, b = bi / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double h = 0, s = 0, l = (max + min) / 2.0;
        double d = max - min;
        if (d > 1e-9)
        {
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - r) < 1e-9) h = (g - b) / d + (g < b ? 6.0 : 0.0);
            else if (Math.Abs(max - g) < 1e-9) h = (b - r) / d + 2.0;
            else h = (r - g) / d + 4.0;
            h /= 6.0;
        }

        double newL = tint < 0 ? l * (1.0 + tint) : l * (1.0 - tint) + tint;
        newL = Math.Clamp(newL, 0.0, 1.0);

        static double HueToRgb(double p, double q, double t)
        {
            if (t < 0) t += 1.0;
            if (t > 1) t -= 1.0;
            if (t < 1.0 / 6.0) return p + (q - p) * 6.0 * t;
            if (t < 1.0 / 2.0) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            return p;
        }

        double outR, outG, outB;
        if (s < 1e-9)
        {
            outR = outG = outB = newL;
        }
        else
        {
            double q = newL < 0.5 ? newL * (1.0 + s) : newL + s - newL * s;
            double p = 2.0 * newL - q;
            outR = HueToRgb(p, q, h + 1.0 / 3.0);
            outG = HueToRgb(p, q, h);
            outB = HueToRgb(p, q, h - 1.0 / 3.0);
        }

        return $"#{Math.Clamp((int)Math.Round(outR * 255), 0, 255):X2}{Math.Clamp((int)Math.Round(outG * 255), 0, 255):X2}{Math.Clamp((int)Math.Round(outB * 255), 0, 255):X2}";
    }

    private static string ExtractPrintableStrings(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] buffer = new byte[Math.Min(fs.Length, 131072)];
        int read = fs.Read(buffer, 0, buffer.Length);
        var sb = new StringBuilder();
        var word = new StringBuilder();
        for (int i = 0; i < read && sb.Length < 8000; i++)
        {
            char c = (char)buffer[i];
            if (c is >= ' ' and <= '~') word.Append(c);
            else
            {
                if (word.Length >= 5 && Regex.IsMatch(word.ToString(), @"[a-zA-Z]{2,}"))
                    sb.AppendLine(word.ToString());
                word.Clear();
            }
        }
        return sb.Length > 0 ? sb.ToString() : "(Dokumen PowerPoint biner)";
    }

    #endregion
}
