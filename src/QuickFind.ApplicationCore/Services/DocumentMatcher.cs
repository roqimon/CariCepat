using System.Globalization;
using System.Text;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

/// <summary>Exact phrase matching with whitespace/compatibility normalization and source offsets.
/// Sections are searched independently so unrelated pages, cells and slides never form a phrase.
/// </summary>
public static class DocumentMatcher
{
    private sealed record MappedText(string Text, List<int> Starts, List<int> Ends);

    public static string Normalize(string text)
    {
        // Offset maps are only needed for actual hits. Indexing and candidate lookup must
        // not allocate two integer arrays and one temporary string per character.
        string compatible = text.Normalize(NormalizationForm.FormKC);
        var result = new StringBuilder(compatible.Length);
        foreach (char ch in compatible)
        {
            if (ch == '\u00ad') continue;
            if (char.IsWhiteSpace(ch))
            {
                if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
            }
            else result.Append(ch);
        }
        if (result.Length > 0 && result[^1] == ' ') result.Length--;
        return result.ToString();
    }

    private static MappedText Map(string text)
    {
        var output = new StringBuilder();
        var starts = new List<int>();
        var ends = new List<int>();
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            int start = elements.ElementIndex;
            string element = elements.GetTextElement();
            foreach (char ch in element.Normalize(NormalizationForm.FormKC))
            {
                if (ch == '\u00ad') continue;
                if (char.IsWhiteSpace(ch))
                {
                    if (output.Length == 0) continue;
                    if (output[^1] == ' ') { ends[^1] = start + element.Length; continue; }
                    output.Append(' ');
                }
                else output.Append(ch);
                starts.Add(start);
                ends.Add(start + element.Length);
            }
        }
        if (output.Length > 0 && output[^1] == ' ')
        {
            output.Length--;
            starts.RemoveAt(starts.Count - 1);
            ends.RemoveAt(ends.Count - 1);
        }
        return new(output.ToString(), starts, ends);
    }

    public static List<DocumentMatch> FindMatches(DocumentContent content, string query,
        CancellationToken cancellationToken = default)
    {
        var result = new List<DocumentMatch>();
        string needle = Normalize(query);
        if (needle.Length == 0) return result;
        for (int i = 0; i < content.Sections.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var section = content.Sections[i];
            if (Normalize(section.Text).IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0) continue;
            var mapped = Map(section.Text);
            int position = 0;
            while (position < mapped.Text.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int idx = mapped.Text.IndexOf(needle, position, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) break;
                int start = mapped.Starts[idx];
                int end = mapped.Ends[idx + needle.Length - 1];
                result.Add(new DocumentMatch {
                    SectionIndex = i, Location = section.Location, PageNumber = section.PageNumber,
                    Start = start, Length = end - start,
                    Glyphs = section.Glyphs.Where(g => g.Start < end && g.Start + g.Length > start).ToList()
                });
                position = idx + needle.Length;
            }
        }
        return result;
    }

    public static string Snippet(DocumentContent content, DocumentMatch match)
    {
        string text = content.Sections[match.SectionIndex].Text;
        int start = Math.Max(0, match.Start - 35);
        int end = Math.Min(text.Length, match.Start + match.Length + 50);
        return (start > 0 ? "…" : "") + Normalize(text[start..end]) + (end < text.Length ? "…" : "");
    }

    /// <summary>Extracts a clean sentence/line-bounded context snippet around a match (ala SeekFast/AstroGrep).</summary>
    public static string ContextSnippet(DocumentContent content, DocumentMatch match)
    {
        string text = content.Sections[match.SectionIndex].Text;
        if (string.IsNullOrEmpty(text)) return string.Empty;

        int matchEnd = Math.Min(text.Length, match.Start + match.Length);
        int lineStart = text.LastIndexOf('\n', Math.Max(0, match.Start - 1));
        int start = lineStart >= 0 && match.Start - lineStart <= 80 ? lineStart + 1 : Math.Max(0, match.Start - 45);

        int lineEnd = text.IndexOf('\n', matchEnd);
        int end = lineEnd >= 0 && lineEnd - matchEnd <= 95 ? lineEnd : Math.Min(text.Length, matchEnd + 65);

        string slice = Normalize(text[start..end]);
        return (start > 0 && lineStart < 0 ? "…" : "") + slice + (end < text.Length && lineEnd < 0 ? "…" : "");
    }
}
