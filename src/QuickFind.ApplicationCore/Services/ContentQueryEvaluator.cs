using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

public enum ContentQueryMode
{
    ExactPhrase,
    BooleanTerms,
    Regex
}

public sealed class ParsedContentQuery
{
    public string RawQuery { get; init; } = string.Empty;
    public ContentQueryMode Mode { get; init; }
    public string ExactPhrase { get; init; } = string.Empty;
    public IReadOnlyList<string> RequiredTerms { get; init; } = Array.Empty<string>();
    public IReadOnlyList<IReadOnlyList<string>> OrGroups { get; init; } = Array.Empty<IReadOnlyList<string>>();
    public IReadOnlyList<string> ExcludedTerms { get; init; } = Array.Empty<string>();
    public Regex? CompiledRegex { get; init; }
    public string? RegexPattern { get; init; }

    public IReadOnlyList<string> PositiveTerms
    {
        get
        {
            if (Mode == ContentQueryMode.ExactPhrase)
                return string.IsNullOrWhiteSpace(ExactPhrase) ? Array.Empty<string>() : new[] { ExactPhrase };
            var terms = new List<string>(RequiredTerms);
            foreach (var group in OrGroups)
                terms.AddRange(group);
            return terms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    public bool HasMinimumLength =>
        Mode switch
        {
            ContentQueryMode.Regex => !string.IsNullOrWhiteSpace(RegexPattern) && RegexPattern.Length >= 2,
            ContentQueryMode.BooleanTerms => PositiveTerms.Any(t => DocumentMatcher.Normalize(t).EnumerateRunes().Count() >= 2),
            _ => DocumentMatcher.Normalize(ExactPhrase).EnumerateRunes().Count() >= 3
        };

    /// <summary>Builds a safe SQLite FTS5 MATCH expression for section_words_fts.</summary>
    public string? ToFts5MatchQuery()
    {
        if (Mode == ContentQueryMode.Regex) return null;

        if (Mode == ContentQueryMode.ExactPhrase)
        {
            var words = TokenizeWords(ExactPhrase);
            if (words.Count == 0) return null;
            return "\"" + string.Join(' ', words) + "\"";
        }

        var clauses = new List<string>();
        foreach (string term in RequiredTerms)
        {
            string? fts = FormatFtsTerm(term);
            if (fts != null) clauses.Add(fts);
        }

        foreach (var group in OrGroups)
        {
            var alts = group.Select(FormatFtsTerm).Where(x => x != null).Cast<string>().ToList();
            if (alts.Count == 1) clauses.Add(alts[0]);
            else if (alts.Count > 1) clauses.Add("(" + string.Join(" OR ", alts) + ")");
        }

        if (clauses.Count == 0) return null;
        string expr = string.Join(" AND ", clauses);

        // FTS5 NOT is binary: positive_expr NOT negative_expr
        var negs = ExcludedTerms.Select(FormatFtsTerm).Where(x => x != null).Cast<string>().ToList();
        if (negs.Count > 0)
        {
            expr = $"({expr}) NOT ({string.Join(" OR ", negs)})";
        }

        return expr;
    }

    private static string? FormatFtsTerm(string term)
    {
        var words = TokenizeWords(term);
        if (words.Count == 0) return null;
        if (words.Count == 1) return $"\"{words[0]}\"";
        return "\"" + string.Join(' ', words) + "\"";
    }

    private static List<string> TokenizeWords(string text)
    {
        string norm = DocumentMatcher.Normalize(text);
        var words = new List<string>();
        var sb = new StringBuilder();
        foreach (char ch in norm)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0)
            {
                words.Add(sb.ToString());
                sb.Clear();
            }
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        return words;
    }
}

public sealed record ContentEvaluationResult(
    List<DocumentMatch> Matches,
    int TotalMatchCount,
    int RelevanceScore,
    string Snippet);

public static class ContentQueryEvaluator
{
    public static ParsedContentQuery Parse(string? rawQuery)
    {
        string trimmed = rawQuery?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return new ParsedContentQuery { RawQuery = trimmed, Mode = ContentQueryMode.ExactPhrase, ExactPhrase = string.Empty };
        }

        // 1. Regex check
        if (TryExtractRegex(trimmed, out string? pattern, out Regex? regex))
        {
            return new ParsedContentQuery
            {
                RawQuery = trimmed,
                Mode = ContentQueryMode.Regex,
                RegexPattern = pattern,
                CompiledRegex = regex
            };
        }

        // 2. Check if explicit boolean operators are present
        var tokens = TokenizeQuery(trimmed);
        bool hasExplicitBoolean = tokens.Any(t =>
            t.Equals("AND", StringComparison.Ordinal) ||
            t.Equals("OR", StringComparison.Ordinal) ||
            t.Equals("NOT", StringComparison.Ordinal) ||
            t is "+" or "&" or "|" ||
            (t.StartsWith('!') && t.Length > 1) ||
            (t.StartsWith('+') && t.Length > 1) ||
            (t.StartsWith('-') && t.Length > 1 && !trimmed.Contains(" - ")));

        if (!hasExplicitBoolean)
        {
            string exact = Unquote(trimmed);
            return new ParsedContentQuery
            {
                RawQuery = trimmed,
                Mode = ContentQueryMode.ExactPhrase,
                ExactPhrase = exact
            };
        }

        // 3. Parse boolean terms / quoted sub-phrases
        var required = new List<string>();
        var orGroups = new List<IReadOnlyList<string>>();
        var excluded = new List<string>();

        bool nextNegated = false;
        var currentOrChain = new List<string>();

        for (int i = 0; i < tokens.Count; i++)
        {
            string tok = tokens[i];
            if (tok.Equals("AND", StringComparison.Ordinal) || tok is "&" or "+")
            {
                FlushOrChain(currentOrChain, required, orGroups);
                continue;
            }
            if (tok.Equals("OR", StringComparison.Ordinal) || tok == "|")
            {
                continue;
            }
            if (tok.Equals("NOT", StringComparison.Ordinal))
            {
                FlushOrChain(currentOrChain, required, orGroups);
                nextNegated = true;
                continue;
            }

            string clean = Unquote(tok);
            if (string.IsNullOrWhiteSpace(clean)) continue;

            if (nextNegated || (tok.StartsWith('!') && tok.Length > 1))
            {
                string negTerm = tok.StartsWith('!') ? clean[1..] : clean;
                if (!string.IsNullOrWhiteSpace(negTerm))
                    excluded.Add(negTerm);
                nextNegated = false;
                continue;
            }

            if (tok.StartsWith('+') && tok.Length > 1)
                clean = clean[1..];

            // Look ahead for OR / |
            bool followedByOr = i + 1 < tokens.Count && (tokens[i + 1].Equals("OR", StringComparison.Ordinal) || tokens[i + 1] == "|");
            if (followedByOr || currentOrChain.Count > 0)
            {
                currentOrChain.Add(clean);
                if (!followedByOr)
                    FlushOrChain(currentOrChain, required, orGroups);
            }
            else
            {
                required.Add(clean);
            }
        }
        FlushOrChain(currentOrChain, required, orGroups);

        if (required.Count == 0 && orGroups.Count == 0)
        {
            return new ParsedContentQuery
            {
                RawQuery = trimmed,
                Mode = ContentQueryMode.ExactPhrase,
                ExactPhrase = Unquote(trimmed)
            };
        }

        return new ParsedContentQuery
        {
            RawQuery = trimmed,
            Mode = ContentQueryMode.BooleanTerms,
            RequiredTerms = required,
            OrGroups = orGroups,
            ExcludedTerms = excluded
        };
    }

    public static ContentEvaluationResult? Evaluate(
        DocumentContent content,
        ParsedContentQuery query,
        string? fileName = null,
        double? bm25Score = null,
        CancellationToken cancellationToken = default)
    {
        if (query.Mode == ContentQueryMode.ExactPhrase)
        {
            if (string.IsNullOrWhiteSpace(query.ExactPhrase)) return null;
            var navigator = DocumentMatchNavigator.CreateExact(content, query.ExactPhrase, cancellationToken);
            if (navigator.Count == 0) return null;

            var details = navigator.Details();
            int score = ComputeRelevanceScore(
                matchCount: navigator.Count,
                distinctTermsMatched: 1,
                totalRequiredGroups: 1,
                hasSameSectionProximity: true,
                minTermDistance: 0,
                isExactPhrase: true,
                fileName: fileName,
                positiveTerms: new[] { query.ExactPhrase },
                bm25Score: bm25Score);

            string snippet = DocumentMatcher.ContextSnippet(content, details[0]);
            return new ContentEvaluationResult(details, navigator.Count, score, snippet);
        }

        if (query.Mode == ContentQueryMode.Regex && query.CompiledRegex != null)
        {
            var matches = new List<DocumentMatch>();
            for (int i = 0; i < content.Sections.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var section = content.Sections[i];
                if (string.IsNullOrEmpty(section.Text)) continue;
                try
                {
                    foreach (Match m in query.CompiledRegex.Matches(section.Text))
                    {
                        if (!m.Success || m.Length == 0) continue;
                        matches.Add(new DocumentMatch
                        {
                            SectionIndex = i,
                            Location = section.Location,
                            PageNumber = section.PageNumber,
                            Start = m.Index,
                            Length = m.Length
                        });
                        if (matches.Count >= 256) break;
                    }
                }
                catch (RegexMatchTimeoutException) { }
                if (matches.Count >= 256) break;
            }

            if (matches.Count == 0) return null;
            int score = ComputeRelevanceScore(matches.Count, 1, 1, true, 0, false, fileName, Array.Empty<string>(), bm25Score);
            return new ContentEvaluationResult(matches, matches.Count, score, DocumentMatcher.ContextSnippet(content, matches[0]));
        }

        // BooleanTerms mode
        foreach (string neg in query.ExcludedTerms)
        {
            var negNav = DocumentMatchNavigator.CreateExact(content, neg, cancellationToken);
            if (negNav.Count > 0) return null;
        }

        var termMatches = new Dictionary<string, List<DocumentMatch>>(StringComparer.OrdinalIgnoreCase);
        foreach (string term in query.PositiveTerms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nav = DocumentMatchNavigator.CreateExact(content, term, cancellationToken);
            if (nav.Count > 0)
                termMatches[term] = nav.Details(64);
        }

        foreach (string req in query.RequiredTerms)
        {
            if (!termMatches.ContainsKey(req)) return null;
        }

        foreach (var group in query.OrGroups)
        {
            if (!group.Any(termMatches.ContainsKey)) return null;
        }

        var allMatches = termMatches.Values
            .SelectMany(list => list)
            .OrderBy(m => m.SectionIndex)
            .ThenBy(m => m.Start)
            .Take(256)
            .ToList();

        if (allMatches.Count == 0) return null;

        // Compute section co-occurrence and minimum character distance between different positive terms
        bool sameSectionCooccurrence = false;
        int bestDistance = int.MaxValue;
        var groupedBySection = allMatches.GroupBy(m => m.SectionIndex);
        foreach (var secGroup in groupedBySection)
        {
            var secHits = secGroup.ToList();
            if (query.PositiveTerms.Count > 1 && secHits.Count >= 2)
            {
                // Check if distinct terms appear in this section
                int distinctInSection = termMatches.Count(kv => kv.Value.Any(m => m.SectionIndex == secGroup.Key));
                if (distinctInSection >= Math.Min(2, termMatches.Count))
                {
                    sameSectionCooccurrence = true;
                    for (int a = 0; a < secHits.Count - 1; a++)
                    {
                        int dist = Math.Abs(secHits[a + 1].Start - (secHits[a].Start + secHits[a].Length));
                        if (dist > 0 && dist < bestDistance) bestDistance = dist;
                    }
                }
            }
        }

        int totalGroups = query.RequiredTerms.Count + query.OrGroups.Count;
        int totalHitCount = termMatches.Values.Sum(v => v.Count);
        int relevance = ComputeRelevanceScore(
            matchCount: totalHitCount,
            distinctTermsMatched: termMatches.Count,
            totalRequiredGroups: Math.Max(1, totalGroups),
            hasSameSectionProximity: sameSectionCooccurrence,
            minTermDistance: bestDistance,
            isExactPhrase: false,
            fileName: fileName,
            positiveTerms: query.PositiveTerms,
            bm25Score: bm25Score);

        return new ContentEvaluationResult(allMatches, totalHitCount, relevance, DocumentMatcher.ContextSnippet(content, allMatches[0]));
    }

    private static int ComputeRelevanceScore(
        int matchCount,
        int distinctTermsMatched,
        int totalRequiredGroups,
        bool hasSameSectionProximity,
        int minTermDistance,
        bool isExactPhrase,
        string? fileName,
        IReadOnlyCollection<string> positiveTerms,
        double? bm25Score)
    {
        double score = 880.0;

        if (isExactPhrase)
            score += 120.0;

        // Term frequency saturation (BM25-style TF saturation)
        double tfSaturation = (matchCount / (matchCount + 2.0)) * 80.0;
        score += tfSaturation;

        // Term coverage bonus
        score += (distinctTermsMatched / (double)Math.Max(1, totalRequiredGroups)) * 40.0;

        // Proximity bonus when distinct terms appear in the same section close together
        if (hasSameSectionProximity)
        {
            score += 45.0;
            if (minTermDistance < 80) score += 35.0;
            else if (minTermDistance < 300) score += 15.0;
        }

        // SQLite FTS5 bm25() returns negative values where more negative = better match
        if (bm25Score.HasValue && bm25Score.Value < 0)
        {
            score += Math.Min(60.0, Math.Abs(bm25Score.Value) * 6.0);
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            foreach (string term in positiveTerms)
            {
                if (!string.IsNullOrWhiteSpace(term) && fileName.Contains(term, StringComparison.OrdinalIgnoreCase))
                    score += 30.0;
            }
        }

        return (int)Math.Round(score);
    }

    private static void FlushOrChain(List<string> chain, List<string> required, List<IReadOnlyList<string>> orGroups)
    {
        if (chain.Count == 0) return;
        if (chain.Count == 1)
            required.Add(chain[0]);
        else
            orGroups.Add(chain.ToArray());
        chain.Clear();
    }

    private static List<string> TokenizeQuery(string input)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        foreach (char c in input)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(c);
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0)
                {
                    list.Add(sb.ToString());
                    sb.Clear();
                }
            }
            else
            {
                sb.Append(c);
            }
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    private static string Unquote(string s) =>
        s.Length >= 2 && s.StartsWith('"') && s.EndsWith('"') ? s[1..^1] : s;

    private static bool TryExtractRegex(string input, out string? pattern, out Regex? compiled)
    {
        pattern = null;
        compiled = null;
        if (input.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            pattern = input[6..].Trim();
        else if (input.Length >= 3 && input.StartsWith('/') && input.EndsWith('/') && input.IndexOf('/', 1) == input.Length - 1)
            pattern = input[1..^1];
        else
            return false;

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
}
