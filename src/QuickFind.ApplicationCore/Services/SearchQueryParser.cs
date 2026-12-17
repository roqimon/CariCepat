using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

/// <summary>
/// Parses rich search queries (extensions, size, modified date, path scope, exclusions,
/// regex, natural Indonesian/English date shortcuts, and OR clauses) consistently across providers.
/// </summary>
public sealed class ParsedSearchQuery
{
    public string RawQuery { get; init; } = string.Empty;
    public IReadOnlyList<string> OrClauses { get; init; } = Array.Empty<string>();
    public string PrimaryClause => OrClauses.Count > 0 ? OrClauses[0] : string.Empty;
    public string ContentKeyword { get; init; } = string.Empty;
    public HashSet<string>? AllowedExtensions { get; init; }
    public string? FilterDisplayLabel { get; init; }
    public bool FolderOnly { get; init; }
    public IReadOnlyList<string> ExcludeTerms { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ScopePaths { get; init; } = Array.Empty<string>();
    public ulong? MinSizeBytes { get; init; }
    public ulong? MaxSizeBytes { get; init; }
    public DateTime? ModifiedAfter { get; init; }
    public DateTime? ModifiedBefore { get; init; }
    public string? RegexPattern { get; init; }
    public Regex? CompiledRegex { get; init; }
    public bool HasMetadataFilters =>
        MinSizeBytes.HasValue || MaxSizeBytes.HasValue ||
        ModifiedAfter.HasValue || ModifiedBefore.HasValue ||
        ExcludeTerms.Count > 0 || ScopePaths.Count > 0 || CompiledRegex != null;

    public bool MatchesResult(SearchResultItem item)
    {
        if (FolderOnly && item.Type != SearchResultType.Folder)
            return false;

        if (AllowedExtensions is { Count: > 0 } &&
            (item.Type != SearchResultType.File || !AllowedExtensions.Contains(Path.GetExtension(item.FullPath))))
            return false;

        if (ScopePaths.Count > 0 && !ScopePaths.Any(scope => IsWithinScope(item.FullPath, scope)))
            return false;

        if (ExcludeTerms.Count > 0)
        {
            foreach (string term in ExcludeTerms)
            {
                if (item.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    item.FullPath.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        if (CompiledRegex != null &&
            !CompiledRegex.IsMatch(item.Title) &&
            !CompiledRegex.IsMatch(item.FullPath))
        {
            return false;
        }

        if (MinSizeBytes.HasValue || MaxSizeBytes.HasValue)
        {
            if (item.Type != SearchResultType.File) return false;
            ulong size = item.FileSize;
            if (size == 0 && File.Exists(item.FullPath))
            {
                try { size = (ulong)new FileInfo(item.FullPath).Length; } catch { }
            }
            if (MinSizeBytes.HasValue && size < MinSizeBytes.Value) return false;
            if (MaxSizeBytes.HasValue && size > MaxSizeBytes.Value) return false;
        }

        if (ModifiedAfter.HasValue || ModifiedBefore.HasValue)
        {
            DateTime? modified = item.DateModified;
            if (!modified.HasValue && !string.IsNullOrWhiteSpace(item.FullPath))
            {
                try
                {
                    if (item.Type == SearchResultType.Folder && Directory.Exists(item.FullPath))
                        modified = Directory.GetLastWriteTime(item.FullPath);
                    else if (File.Exists(item.FullPath))
                        modified = File.GetLastWriteTime(item.FullPath);
                }
                catch { }
            }
            if (!modified.HasValue) return false;
            if (ModifiedAfter.HasValue && modified.Value < ModifiedAfter.Value) return false;
            if (ModifiedBefore.HasValue && modified.Value > ModifiedBefore.Value) return false;
        }

        return true;
    }

    public string ToEverythingQuery(string clause)
    {
        var parts = new List<string>();
        if (FolderOnly) parts.Add("folder:");

        if (AllowedExtensions is { Count: > 0 })
        {
            var exts = AllowedExtensions.Select(e => e.TrimStart('.')).Where(e => e.Length > 0);
            parts.Add("ext:" + string.Join(';', exts));
        }

        foreach (string scope in ScopePaths)
        {
            parts.Add($"\"{scope.TrimEnd('\\')}\\\"");
        }

        if (MinSizeBytes.HasValue)
            parts.Add($"size:>={MinSizeBytes.Value}");
        if (MaxSizeBytes.HasValue)
            parts.Add($"size:<={MaxSizeBytes.Value}");

        if (ModifiedAfter.HasValue)
            parts.Add($"dm:>={ModifiedAfter.Value:yyyy-MM-dd}");
        if (ModifiedBefore.HasValue)
            parts.Add($"dm:<={ModifiedBefore.Value:yyyy-MM-dd}");

        foreach (string ex in ExcludeTerms)
            parts.Add(ex.Contains(' ') ? $"!\"{ex}\"" : $"!{ex}");

        if (!string.IsNullOrWhiteSpace(RegexPattern))
            parts.Add($"regex:{RegexPattern}");

        if (!string.IsNullOrWhiteSpace(clause))
            parts.Add(clause);

        return string.Join(' ', parts).Trim();
    }

    private static bool IsWithinScope(string fullPath, string scope)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(scope)) return false;
        try
        {
            string normalizedScope = Path.GetFullPath(scope).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedPath = Path.GetFullPath(fullPath);
            return normalizedPath.Equals(normalizedScope, StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.StartsWith(normalizedScope + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return fullPath.StartsWith(scope, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public static class SearchQueryParser
{
    public static ParsedSearchQuery Parse(string? rawQuery, DateTime? nowOverride = null)
    {
        string trimmed = rawQuery?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new ParsedSearchQuery { RawQuery = trimmed };
        }

        DateTime now = nowOverride ?? DateTime.Now;
        var tokens = SplitPreservingQuotes(trimmed);

        HashSet<string>? allowedExtensions = null;
        string? filterDisplayLabel = null;
        bool folderOnly = false;
        var excludeTerms = new List<string>();
        var scopePaths = new List<string>();
        ulong? minSize = null;
        ulong? maxSize = null;
        DateTime? modAfter = null;
        DateTime? modBefore = null;
        string? regexPattern = null;
        Regex? compiledRegex = null;

        var remainingNameTokens = new List<string>();
        var remainingContentTokens = new List<string>();

        // Kata jenis file polos ("word", "excel", "pdf", "ppt", "folder") hanya diperlakukan
        // sebagai filter bila ada kata lain yang tersisa; query yang hanya berisi kata itu
        // tetap mencari nama file seperti biasa.
        int keywordFilterCount = tokens.Count(t => !t.StartsWith('"') && TryParsePlainTypeKeyword(Unquote(t).ToLowerInvariant(), out _));
        bool allowPlainTypeKeywords = keywordFilterCount > 0 && keywordFilterCount < tokens.Count;

        foreach (string token in tokens)
        {
            string unquoted = Unquote(token);
            string low = unquoted.ToLowerInvariant();

            if (low is "folder:" or "type:folder")
            {
                folderOnly = true;
                continue;
            }

            if (allowPlainTypeKeywords && !token.StartsWith('"') && TryParsePlainTypeKeyword(low, out string plainKind))
            {
                if (plainKind == "folder")
                {
                    folderOnly = true;
                }
                else if (TryParseExtensionFilter("." + plainKind, out var plainExts, out var plainLabel))
                {
                    allowedExtensions ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string ext in plainExts) allowedExtensions.Add(ext);
                    filterDisplayLabel = filterDisplayLabel == null ? plainLabel : "Multi-Ekstensi";
                }
                continue;
            }

            if (TryParseExtensionFilter(low, out var exts, out var label))
            {
                allowedExtensions ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string ext in exts) allowedExtensions.Add(ext);
                filterDisplayLabel = filterDisplayLabel == null ? label : "Multi-Ekstensi";
                continue;
            }

            if (TryParseScope(unquoted, out string? scope))
            {
                scopePaths.Add(scope);
                continue;
            }

            if (TryParseSize(low, out ulong? parsedMin, out ulong? parsedMax))
            {
                if (parsedMin.HasValue) minSize = parsedMin;
                if (parsedMax.HasValue) maxSize = parsedMax;
                continue;
            }

            if (TryParseDateModified(low, now, out DateTime? parsedAfter, out DateTime? parsedBefore))
            {
                if (parsedAfter.HasValue) modAfter = parsedAfter;
                if (parsedBefore.HasValue) modBefore = parsedBefore;
                continue;
            }

            if (TryParseRegex(token, unquoted, out string? pattern, out Regex? rx))
            {
                regexPattern = pattern;
                compiledRegex = rx;
                remainingContentTokens.Add(token);
                continue;
            }

            if (unquoted.StartsWith('!') && unquoted.Length > 1)
            {
                excludeTerms.Add(unquoted[1..]);
                remainingContentTokens.Add(token);
                continue;
            }

            string nameToken = token;
            if (token.Contains('\\') && !token.Contains(':'))
            {
                folderOnly = true;
            }
            else if (token.Length > 1 && token.EndsWith('/') && !token.StartsWith('/') && !token.Contains(':'))
            {
                // "kma/" -> hanya folder bernama "kma"
                folderOnly = true;
                nameToken = token.TrimEnd('/');
            }

            if (nameToken.Length == 0) continue;
            remainingNameTokens.Add(nameToken);
            remainingContentTokens.Add(nameToken);
        }

        // Apply safe natural-language date shortcuts only when paired with a type/filter token
        // so searching literal filenames like "laporan minggu lalu" still works undisturbed.
        if ((allowedExtensions != null || folderOnly) && !modAfter.HasValue && !modBefore.HasValue)
        {
            ExtractNaturalDatePhrase(remainingNameTokens, now, ref modAfter, ref modBefore);
            ExtractNaturalDatePhrase(remainingContentTokens, now, ref modAfter, ref modBefore);
        }

        string queryCleaned = string.Join(' ', remainingNameTokens).Replace('\\', ' ').Trim();
        var orClauses = SplitOrClauses(queryCleaned);
        string contentKeyword = string.Join(' ', remainingContentTokens).Trim();

        return new ParsedSearchQuery
        {
            RawQuery = trimmed,
            OrClauses = orClauses,
            ContentKeyword = contentKeyword,
            AllowedExtensions = allowedExtensions,
            FilterDisplayLabel = filterDisplayLabel,
            FolderOnly = folderOnly,
            ExcludeTerms = excludeTerms,
            ScopePaths = scopePaths,
            MinSizeBytes = minSize,
            MaxSizeBytes = maxSize,
            ModifiedAfter = modAfter,
            ModifiedBefore = modBefore,
            RegexPattern = regexPattern,
            CompiledRegex = compiledRegex
        };
    }

    private static List<string> SplitPreservingQuotes(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        foreach (char c in input)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                current.Append(c);
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }

    private static string Unquote(string token) =>
        token.Length >= 2 && token.StartsWith('"') && token.EndsWith('"') ? token[1..^1] : token;

    private static bool TryParsePlainTypeKeyword(string low, out string kind)
    {
        kind = low switch
        {
            "word" or "excel" or "pdf" or "ppt" or "powerpoint" or "folder" => low,
            _ => string.Empty
        };
        return kind.Length > 0;
    }

    private static bool TryParseExtensionFilter(string low, out string[] extensions, out string label)
    {
        extensions = Array.Empty<string>();
        label = string.Empty;

        if (low.StartsWith("ext:", StringComparison.Ordinal))
        {
            var raw = low[4..].Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (raw.Length == 0) return false;
            extensions = raw.Select(e => e.StartsWith('.') ? e : "." + e).ToArray();
            label = string.Join(", ", extensions.Select(e => "*" + e));
            return true;
        }

        if (!low.StartsWith('.') || low.Length <= 1 || low.Contains('\\') || low.Contains('/') || low.Contains('|'))
            return false;

        string extName = low.TrimStart('.');
        switch (extName)
        {
            case "excel" or "xls" or "xlsx" or "sheet":
                extensions = new[] { ".xlsx", ".xls", ".xlsm", ".xlsb", ".csv", ".ods" };
                label = "Excel/Spreadsheet";
                return true;
            case "word" or "doc" or "docx" or "dokumen":
                extensions = new[] { ".docx", ".doc", ".rtf", ".odt" };
                label = "Word/Dokumen";
                return true;
            case "ppt" or "pptx" or "powerpoint" or "slide":
                extensions = new[] { ".pptx", ".ppt", ".odp" };
                label = "PowerPoint";
                return true;
            case "pdf":
                extensions = new[] { ".pdf" };
                label = "PDF";
                return true;
            case "gambar" or "foto" or "image" or "img":
                extensions = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff" };
                label = "Gambar/Foto";
                return true;
            case "teks" or "txt" or "text":
                extensions = new[] { ".txt", ".log", ".md" };
                label = "Teks";
                return true;
            default:
                extensions = new[] { low };
                label = "*" + low;
                return true;
        }
    }

    private static bool TryParseScope(string unquoted, out string scope)
    {
        scope = string.Empty;
        if (unquoted.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
            scope = Unquote(unquoted[5..]);
        else if (unquoted.StartsWith("in:", StringComparison.OrdinalIgnoreCase))
            scope = Unquote(unquoted[3..]);
        else
            return false;

        return !string.IsNullOrWhiteSpace(scope);
    }

    private static bool TryParseSize(string low, out ulong? minSize, out ulong? maxSize)
    {
        minSize = null;
        maxSize = null;
        if (!low.StartsWith("size:", StringComparison.Ordinal)) return false;
        string expr = low[5..].Trim();
        if (string.IsNullOrEmpty(expr)) return false;

        if (expr.Contains(".."))
        {
            var bounds = expr.Split("..", 2);
            if (TryParseSizeValue(bounds[0], out ulong lo) && TryParseSizeValue(bounds[1], out ulong hi))
            {
                minSize = lo;
                maxSize = hi;
                return true;
            }
            return false;
        }

        string op = "=";
        if (expr.StartsWith(">=") || expr.StartsWith("<=")) { op = expr[..2]; expr = expr[2..]; }
        else if (expr.StartsWith('>') || expr.StartsWith('<')) { op = expr[..1]; expr = expr[1..]; }

        if (!TryParseSizeValue(expr, out ulong bytes)) return false;

        switch (op)
        {
            case ">": minSize = bytes + 1; break;
            case ">=": minSize = bytes; break;
            case "<": maxSize = bytes > 0 ? bytes - 1 : 0; break;
            case "<=": maxSize = bytes; break;
            default: minSize = bytes; maxSize = bytes; break;
        }
        return true;
    }

    private static bool TryParseSizeValue(string text, out ulong bytes)
    {
        bytes = 0;
        text = text.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text)) return false;

        ulong multiplier = 1;
        if (text.EndsWith("gb")) { multiplier = 1024UL * 1024 * 1024; text = text[..^2]; }
        else if (text.EndsWith("mb")) { multiplier = 1024UL * 1024; text = text[..^2]; }
        else if (text.EndsWith("kb")) { multiplier = 1024UL; text = text[..^2]; }
        else if (text.EndsWith('g')) { multiplier = 1024UL * 1024 * 1024; text = text[..^1]; }
        else if (text.EndsWith('m')) { multiplier = 1024UL * 1024; text = text[..^1]; }
        else if (text.EndsWith('k')) { multiplier = 1024UL; text = text[..^1]; }
        else if (text.EndsWith('b')) { text = text[..^1]; }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || num < 0)
            return false;

        bytes = (ulong)(num * multiplier);
        return true;
    }

    private static bool TryParseDateModified(string low, DateTime now, out DateTime? after, out DateTime? before)
    {
        after = null;
        before = null;
        if (!low.StartsWith("dm:", StringComparison.Ordinal) && !low.StartsWith("date:", StringComparison.Ordinal))
            return false;

        string expr = low[(low.IndexOf(':') + 1)..].Trim();
        if (string.IsNullOrEmpty(expr)) return false;

        switch (expr)
        {
            case "today" or "hariini":
                after = now.Date;
                return true;
            case "yesterday" or "kemarin":
                after = now.Date.AddDays(-1);
                before = now.Date.AddTicks(-1);
                return true;
            case "thisweek" or "week" or "mingguini" or "minggulalu" or "lastweek":
                after = now.Date.AddDays(-7);
                return true;
            case "thismonth" or "month" or "bulanini" or "bulanlalu" or "lastmonth":
                after = now.Date.AddDays(-30);
                return true;
        }

        string op = "=";
        if (expr.StartsWith(">=") || expr.StartsWith("<=")) { op = expr[..2]; expr = expr[2..]; }
        else if (expr.StartsWith('>') || expr.StartsWith('<')) { op = expr[..1]; expr = expr[1..]; }

        if (!DateTime.TryParseExact(expr, new[] { "yyyy-MM-dd", "dd-MM-yyyy", "yyyy/MM/dd" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
            return false;

        switch (op)
        {
            case ">": after = dt.Date.AddDays(1); break;
            case ">=": after = dt.Date; break;
            case "<": before = dt.Date.AddTicks(-1); break;
            case "<=": before = dt.Date.AddDays(1).AddTicks(-1); break;
            default: after = dt.Date; before = dt.Date.AddDays(1).AddTicks(-1); break;
        }
        return true;
    }

    private static bool TryParseRegex(string rawToken, string unquoted, out string? pattern, out Regex? compiled)
    {
        pattern = null;
        compiled = null;

        if (unquoted.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            pattern = unquoted[6..];
        }
        else if (rawToken.Length >= 3 && rawToken.StartsWith('/') && rawToken.EndsWith('/'))
        {
            pattern = rawToken[1..^1];
        }
        else
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(pattern)) return false;
        try
        {
            compiled = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));
            return true;
        }
        catch
        {
            pattern = null;
            compiled = null;
            return false;
        }
    }

    private static void ExtractNaturalDatePhrase(List<string> tokens, DateTime now, ref DateTime? after, ref DateTime? before)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            string cur = tokens[i].ToLowerInvariant();
            string next = i + 1 < tokens.Count ? tokens[i + 1].ToLowerInvariant() : string.Empty;
            string pair = $"{cur} {next}";

            if (pair is "hari ini")
            {
                after = now.Date;
                tokens.RemoveRange(i, 2);
                return;
            }
            if (pair is "minggu ini" or "minggu lalu" or "this week" or "last week")
            {
                after = now.Date.AddDays(-7);
                tokens.RemoveRange(i, 2);
                return;
            }
            if (pair is "bulan ini" or "bulan lalu" or "this month" or "last month")
            {
                after = now.Date.AddDays(-30);
                tokens.RemoveRange(i, 2);
                return;
            }
            if (cur is "kemarin" or "yesterday")
            {
                after = now.Date.AddDays(-1);
                before = now.Date.AddTicks(-1);
                tokens.RemoveAt(i);
                return;
            }
            if (cur is "today")
            {
                after = now.Date;
                tokens.RemoveAt(i);
                return;
            }
        }
    }

    private static List<string> SplitOrClauses(string queryCleaned)
    {
        var orQueries = new List<string>();
        if (string.IsNullOrWhiteSpace(queryCleaned)) return orQueries;

        var slashSplit = queryCleaned.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in slashSplit)
        {
            var tokensInPart = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var currentClause = new List<string>();

            foreach (string w in tokensInPart)
            {
                if (w.Equals("or", StringComparison.OrdinalIgnoreCase))
                {
                    if (currentClause.Count > 0)
                    {
                        orQueries.Add(string.Join(' ', currentClause));
                        currentClause.Clear();
                    }
                }
                else
                {
                    currentClause.Add(w);
                }
            }

            if (currentClause.Count > 0)
                orQueries.Add(string.Join(' ', currentClause));
        }

        if (orQueries.Count == 0 && !string.IsNullOrWhiteSpace(queryCleaned))
            orQueries.Add(queryCleaned);

        return orQueries;
    }
}
