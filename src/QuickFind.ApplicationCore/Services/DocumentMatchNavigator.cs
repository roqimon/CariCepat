using System.Collections;
using System.Globalization;
using System.Text;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

/// <summary>Exact counts and random-access locations with sparse checkpoints, not one object per hit.</summary>
public sealed class DocumentMatchNavigator : IReadOnlyList<DocumentMatch>
{
    private readonly record struct Atom(char Value, int Start, int End);
    private readonly record struct TextPoint(int Normalized, int Source);
    private sealed class SectionIndex
    {
        public string Text = "";
        public List<TextPoint> TextPoints = new();
        public List<int> Hits = new();
        public int Count;
        public int First;
    }
    private readonly DocumentContent _document;
    private readonly string _needle;
    private readonly List<SectionIndex> _sections = new();
    private readonly List<DocumentMatch>? _precomputed;
    public int Count { get; }

    public DocumentMatchNavigator(DocumentContent document, string query, CancellationToken token = default)
        : this(document, query, exactOnly: false, token)
    {
    }

    internal static DocumentMatchNavigator CreateExact(DocumentContent document, string exactPhrase, CancellationToken token = default) =>
        new(document, exactPhrase, exactOnly: true, token);

    private DocumentMatchNavigator(DocumentContent document, string query, bool exactOnly, CancellationToken token)
    {
        _document = document;
        if (!exactOnly)
        {
            var parsed = ContentQueryEvaluator.Parse(query);
            if (parsed.Mode != ContentQueryMode.ExactPhrase)
            {
                _needle = string.Empty;
                var eval = ContentQueryEvaluator.Evaluate(document, parsed, cancellationToken: token);
                _precomputed = eval?.Matches ?? new List<DocumentMatch>();
                int offset = 0;
                for (int s = 0; s < document.Sections.Count; s++)
                {
                    int secCount = _precomputed.Count(m => m.SectionIndex == s);
                    _sections.Add(new SectionIndex { First = offset, Count = secCount });
                    offset += secCount;
                }
                Count = _precomputed.Count;
                return;
            }
            query = parsed.ExactPhrase;
        }

        _needle = DocumentMatcher.Normalize(query);
        int total = 0;
        foreach (var section in document.Sections)
        {
            token.ThrowIfCancellationRequested();
            var index = new SectionIndex { First = total };
            if (_needle.Length > 0)
            {
                var text = new StringBuilder(section.Text.Length);
                int nextPoint = 0, previousSource = -1;
                foreach (var atom in Atoms(section.Text))
                {
                    if ((text.Length & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (text.Length >= nextPoint && atom.Value != ' ' && atom.Start != previousSource)
                    { index.TextPoints.Add(new(text.Length, atom.Start)); nextPoint = text.Length + 4096; }
                    previousSource = atom.Start;
                    text.Append(atom.Value);
                }
                index.Text = text.ToString();
                int at = 0;
                while ((at = index.Text.IndexOf(_needle, at, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    if ((index.Count & 255) == 0) { token.ThrowIfCancellationRequested(); index.Hits.Add(at); }
                    index.Count++; at += _needle.Length;
                }
            }
            total = checked(total + index.Count); _sections.Add(index);
        }
        Count = total;
    }

    public DocumentMatch this[int ordinal]
    {
        get
        {
            if (ordinal < 0 || ordinal >= Count) throw new ArgumentOutOfRangeException(nameof(ordinal));
            if (_precomputed != null) return _precomputed[ordinal];
            int low = 0, high = _sections.Count - 1;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (_sections[mid].First + _sections[mid].Count <= ordinal) low = mid + 1; else high = mid;
            }
            var index = _sections[low]; int local = ordinal - index.First;
            int position = index.Hits[local / 256];
            for (int i = local / 256 * 256; i < local; i++)
                position = index.Text.IndexOf(_needle, position + _needle.Length, StringComparison.OrdinalIgnoreCase);
            int point = 0, right = index.TextPoints.Count - 1;
            while (point < right)
            {
                int mid = (point + right + 1) / 2;
                if (index.TextPoints[mid].Normalized <= position) point = mid; else right = mid - 1;
            }
            var checkpoint = index.TextPoints[point];
            int normalized = checkpoint.Normalized, start = -1, end = -1;
            foreach (var atom in Atoms(_document.Sections[low].Text, checkpoint.Source))
            {
                if (normalized == position) start = atom.Start;
                if (normalized == position + _needle.Length - 1) { end = atom.End; break; }
                normalized++;
            }
            if (start < 0 || end < start) throw new InvalidDataException("Pemetaan lokasi kecocokan tidak valid.");
            var section = _document.Sections[low];
            return new DocumentMatch { SectionIndex = low, Location = section.Location, PageNumber = section.PageNumber,
                Start = start, Length = end - start,
                Glyphs = section.Glyphs.Count == 0 ? new() : section.Glyphs.Where(g => g.Start < end && g.Start + g.Length > start).ToList() };
        }
    }

    public IEnumerable<(int Ordinal, DocumentMatch Match)> InWindow(int sectionIndex, int sourceStart, int sourceEnd)
    {
        var section = _sections[sectionIndex]; int low = 0, high = section.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (this[section.First + mid].Start < sourceStart) low = mid + 1; else high = mid;
        }
        for (int i = low; i < section.Count; i++)
        {
            int ordinal = section.First + i; var match = this[ordinal];
            if (match.Start >= sourceEnd) yield break;
            if (match.Start + match.Length <= sourceEnd) yield return (ordinal, match);
        }
    }

    public List<DocumentMatch> Details(int maximum = 256) => Enumerable.Range(0, Math.Min(Count, maximum)).Select(i => this[i]).ToList();
    public IEnumerator<DocumentMatch> GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static IEnumerable<Atom> Atoms(string text, int offset = 0)
    {
        bool hasText = false, whitespace = false; int spaceStart = 0, spaceEnd = 0;
        for (int at = offset; at < text.Length;)
        {
            int start = at;
            string? expansion = null;
            char value = text[at];
            bool combiningNext = at + 1 < text.Length && char.GetUnicodeCategory(text, at + 1) is
                UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (value < 128 && !combiningNext) at++;
            else { var element = StringInfo.GetNextTextElement(text, at); at += element.Length; expansion = element.Normalize(NormalizationForm.FormKC); }
            int length = expansion?.Length ?? 1;
            for (int i = 0; i < length; i++)
            {
                char ch = expansion == null ? value : expansion[i];
                if (ch == '\u00ad') continue;
                if (char.IsWhiteSpace(ch))
                {
                    if (!whitespace) spaceStart = start;
                    spaceEnd = at; whitespace = true; continue;
                }
                if (whitespace && hasText) yield return new Atom(' ', spaceStart, spaceEnd);
                whitespace = false; hasText = true;
                yield return new Atom(ch, start, at);
            }
        }
    }
}
