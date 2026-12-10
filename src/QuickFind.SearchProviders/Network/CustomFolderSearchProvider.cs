using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;

namespace QuickFind.SearchProviders.Network;

/// <summary>
/// Mengindeks dan mencari file di folder kustom atau Network Share (NAS/Server bersama).
/// </summary>
public class CustomFolderSearchProvider : ISearchProvider
{
    public string Name => "Shared & Custom Folders";

    private volatile IReadOnlyList<SearchResultItem> _indexedItems = Array.Empty<SearchResultItem>();
    private readonly object _indexLock = new();
    private bool _isIndexing;

    public int IndexedCount => _indexedItems.Count;
    public bool IsIndexing => _isIndexing;

    public async Task RebuildIndexAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default)
    {
        var validFolders = folderPaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (validFolders.Count == 0)
        {
            _indexedItems = Array.Empty<SearchResultItem>();
            return;
        }

        lock (_indexLock)
        {
            if (_isIndexing) return;
            _isIndexing = true;
        }

        try
        {
            var items = new List<SearchResultItem>();
            await Task.Factory.StartNew(() =>
            {
                using var background = new QuickFind.SearchProviders.BackgroundWorkScope();
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    ReturnSpecialDirectories = false
                };

                foreach (var folder in validFolders)
                {
                    if (cancellationToken.IsCancellationRequested) break;

                    try
                    {
                        foreach (var filePath in Directory.EnumerateFiles(folder, "*", options))
                        {
                            if (cancellationToken.IsCancellationRequested) break;
                            try
                            {
                                var info = new FileInfo(filePath);
                                items.Add(new SearchResultItem
                                {
                                    Title = info.Name,
                                    Subtitle = $"[Shared] {info.DirectoryName}",
                                    FullPath = info.FullName,
                                    Type = SearchResultType.File,
                                    FileSize = (ulong)info.Length,
                                    DateModified = info.LastWriteTime,
                                    Score = 500
                                });
                            }
                            catch
                            {
                                // Abaikan file yang tidak bisa diakses
                            }
                        }
                    }
                    catch
                    {
                        // Abaikan folder yang tidak dapat diakses
                    }
                }
            }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            _indexedItems = items;
        }
        finally
        {
            _isIndexing = false;
        }
    }

    public IReadOnlyList<string> GetIndexedFilePaths()
    {
        return _indexedItems.Select(i => i.FullPath).ToList();
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        var snapshot = _indexedItems;
        if (snapshot.Count == 0 || string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = new List<SearchResultItem>();

        foreach (var item in snapshot)
        {
            if (cancellationToken.IsCancellationRequested || matches.Count >= maxResults)
                break;

            bool allMatch = true;
            foreach (var token in tokens)
            {
                if (!item.Title.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !item.FullPath.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                matches.Add(new SearchResultItem
                {
                    Title = item.Title,
                    Subtitle = item.Subtitle,
                    FullPath = item.FullPath,
                    Type = item.Type,
                    FileSize = item.FileSize,
                    DateModified = item.DateModified,
                    Score = item.Title.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase) ? 750 : 600
                });
            }
        }

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(matches);
    }
}
