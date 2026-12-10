using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.ApplicationCore.Interfaces;

public interface ISearchProvider
{
    string Name { get; }
    Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default);
}

public interface IFileSearchProvider : ISearchProvider
{
    Task<IReadOnlyList<SearchResultItem>> SearchMultiAsync(
        IReadOnlyList<string> queries,
        IReadOnlyCollection<string>? allowedExtensions,
        int maxResults,
        CancellationToken cancellationToken = default);
}
