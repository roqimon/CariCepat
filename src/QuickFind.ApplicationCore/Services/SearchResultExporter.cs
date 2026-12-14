using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

/// <summary>Exports search results to CSV, plain text, or HTML reports (ala SeekFast / SearchMyFiles).</summary>
public static class SearchResultExporter
{
    public static void Export(string outputPath, IReadOnlyList<SearchResultItem> items, string query = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(items);

        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        string content = ext switch
        {
            ".csv" => ToCsv(items),
            ".html" or ".htm" => ToHtml(items, query),
            _ => ToPlainText(items, query)
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        File.WriteAllText(outputPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static string ToCsv(IReadOnlyList<SearchResultItem> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Title,Type,FullPath,SizeBytes,DateModified,MatchCount,Location,Subtitle");
        foreach (var item in items)
        {
            string location = item.Matches.Count > 0 ? item.Matches[0].Location : string.Empty;
            string date = item.DateModified?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty;
            sb.Append(CsvCell(item.Title)).Append(',')
              .Append(CsvCell(item.Type.ToString())).Append(',')
              .Append(CsvCell(item.FullPath)).Append(',')
              .Append(item.FileSize).Append(',')
              .Append(CsvCell(date)).Append(',')
              .Append(item.MatchCount).Append(',')
              .Append(CsvCell(location)).Append(',')
              .AppendLine(CsvCell(item.Subtitle));
        }
        return sb.ToString();
    }

    public static string ToPlainText(IReadOnlyList<SearchResultItem> items, string query = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CariCepat Export — Query: {query}");
        sb.AppendLine($"Total: {items.Count} item ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine(new string('-', 72));
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            sb.AppendLine($"{i + 1}. {item.Title} [{item.Type}]");
            sb.AppendLine($"   Path: {item.FullPath}");
            if (item.MatchCount > 0)
                sb.AppendLine($"   Isi : {item.MatchCount} kecocokan ({item.Matches[0].Location}) — {item.Subtitle}");
            if (item.DateModified.HasValue)
                sb.AppendLine($"   Ubah: {item.DateModified.Value:yyyy-MM-dd HH:mm:ss} | Ukuran: {item.FileSize:N0} B");
        }
        return sb.ToString();
    }

    public static string ToHtml(IReadOnlyList<SearchResultItem> items, string query = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html lang=\"id\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>CariCepat Export - {WebUtility.HtmlEncode(query)}</title>");
        sb.AppendLine("<style>body{font-family:Segoe UI,sans-serif;margin:24px;color:#1f2937}table{border-collapse:collapse;width:100%}th,td{border:1px solid #d1d5db;padding:8px;text-align:left;font-size:13px}th{background:#f3f4f6}</style>");
        sb.AppendLine("</head><body>");
        sb.AppendLine($"<h2>CariCepat — Hasil Pencarian ({items.Count} item)</h2>");
        sb.AppendLine($"<p><strong>Query:</strong> {WebUtility.HtmlEncode(query)} | <strong>Waktu:</strong> {DateTime.Now:yyyy-MM-dd HH:mm:ss}</p>");
        sb.AppendLine("<table><thead><tr><th>Nama</th><th>Jenis</th><th>Lokasi</th><th>Ukuran (B)</th><th>Diubah</th><th>Kecocokan</th></tr></thead><tbody>");
        foreach (var item in items)
        {
            string date = item.DateModified?.ToString("yyyy-MM-dd HH:mm") ?? "-";
            string match = item.MatchCount > 0 ? $"{item.MatchCount} ({item.Matches[0].Location})" : "-";
            sb.Append("<tr>")
              .Append($"<td>{WebUtility.HtmlEncode(item.Title)}</td>")
              .Append($"<td>{WebUtility.HtmlEncode(item.Type.ToString())}</td>")
              .Append($"<td>{WebUtility.HtmlEncode(item.FullPath)}</td>")
              .Append($"<td>{item.FileSize:N0}</td>")
              .Append($"<td>{WebUtility.HtmlEncode(date)}</td>")
              .Append($"<td>{WebUtility.HtmlEncode(match)}</td>")
              .AppendLine("</tr>");
        }
        sb.AppendLine("</tbody></table></body></html>");
        return sb.ToString();
    }

    private static string CsvCell(string? value)
    {
        string text = value ?? string.Empty;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
