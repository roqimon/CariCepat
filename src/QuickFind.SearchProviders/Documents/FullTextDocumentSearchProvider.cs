using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;

namespace QuickFind.SearchProviders.Documents;

public sealed class FullTextDocumentSearchProvider
{
    public event Action<string, string>? ExtractionFailed;

    public Task<IReadOnlyList<SearchResultItem>> SearchContentAsync(IEnumerable<string> candidateFilePaths,
        string keyword, int maxResults = 20, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            var results = new List<SearchResultItem>();
            if (string.IsNullOrWhiteSpace(keyword) || maxResults <= 0) return results;
            var parsed = ContentQueryEvaluator.Parse(keyword);
            if (!parsed.HasMinimumLength && parsed.Mode != ContentQueryMode.ExactPhrase) return results;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int collectCap = Math.Max(maxResults * 2, maxResults);
            foreach (var path in candidateFilePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= collectCap) break;
                if (!seen.Add(path) || !File.Exists(path) ||
                    !DocumentTextExtractor.SupportedExtensions.Contains(Path.GetExtension(path))) continue;
                try
                {
                    var content = DocumentTextExtractor.Extract(path, cancellationToken);
                    var eval = ContentQueryEvaluator.Evaluate(content, parsed, Path.GetFileName(path), cancellationToken: cancellationToken);
                    if (eval == null) continue;
                    results.Add(CreateResult(path, eval));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { ExtractionFailed?.Invoke(path, ex.Message); }
            }
            return results.OrderByDescending(r => r.Score).ThenByDescending(r => r.MatchCount).Take(maxResults).ToList();
        }, cancellationToken);

    internal static SearchResultItem CreateResult(string path, ContentEvaluationResult eval)
    {
        var info = new FileInfo(path);
        return new SearchResultItem
        {
            Title = info.Name,
            FullPath = info.FullName,
            Type = SearchResultType.File,
            Subtitle = $"[Isi {eval.Matches[0].Location}] {eval.Snippet} • {eval.TotalMatchCount} kecocokan",
            FileSize = (ulong)info.Length,
            DateModified = info.LastWriteTime,
            Score = eval.RelevanceScore,
            Matches = eval.Matches,
            TotalMatchCount = eval.TotalMatchCount
        };
    }

    internal static SearchResultItem CreateResult(string path, DocumentContent content, List<DocumentMatch> matches, int score, int? total = null)
    {
        var info = new FileInfo(path);
        return new SearchResultItem {
            Title = info.Name, FullPath = info.FullName, Type = SearchResultType.File,
            Subtitle = $"[Isi {matches[0].Location}] {DocumentMatcher.Snippet(content, matches[0])} • {total ?? matches.Count} kecocokan",
            FileSize = (ulong)info.Length, DateModified = info.LastWriteTime, Score = score, Matches = matches, TotalMatchCount = total ?? matches.Count
        };
    }
}
