using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Services;

/// <summary>
/// Publishes fast name-search results before slower full-text results arrive.
/// </summary>
public static class ProgressiveSearchPipeline
{
    public static async Task ExecuteAsync(
        Task<IReadOnlyList<SearchResultItem>> nameSearchTask,
        Func<CancellationToken, Task<IReadOnlyList<SearchResultItem>>> startContentSearch,
        Action<IReadOnlyList<SearchResultItem>> publishNameResults,
        Action<IReadOnlyList<SearchResultItem>, IReadOnlyList<SearchResultItem>> publishCombinedResults,
        CancellationToken cancellationToken,
        bool publishEmptyContentResults = false)
    {
        ArgumentNullException.ThrowIfNull(nameSearchTask);
        ArgumentNullException.ThrowIfNull(startContentSearch);
        ArgumentNullException.ThrowIfNull(publishNameResults);
        ArgumentNullException.ThrowIfNull(publishCombinedResults);

        IReadOnlyList<SearchResultItem> nameResults = await nameSearchTask.ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested) return;
        publishNameResults(nameResults);

        if (cancellationToken.IsCancellationRequested) return;
        IReadOnlyList<SearchResultItem> contentResults = await startContentSearch(cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || (contentResults.Count == 0 && !publishEmptyContentResults)) return;
        publishCombinedResults(nameResults, contentResults);
    }
}
