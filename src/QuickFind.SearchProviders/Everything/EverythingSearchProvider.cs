using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;
using QuickFind.LocalData;

namespace QuickFind.SearchProviders.Everything;

public sealed class EverythingSearchProvider : IFileSearchProvider, IDisposable
{
    public string Name => "Everything";
    public bool IsConnected => _client != IntPtr.Zero;

    private const string DLL_NAME = "Everything3_x64.dll";
    private readonly string _instanceName;
    private IntPtr _client = IntPtr.Zero;
    private readonly object _lock = new();

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr Everything3_ConnectW(string? lpInstanceName);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_DestroyClient(IntPtr client);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern IntPtr Everything3_CreateSearchState();

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_DestroySearchState(IntPtr state);

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Everything3_SetSearchTextW(IntPtr state, string text);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_SetSearchViewportCount(IntPtr state, nuint count);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern IntPtr Everything3_Search(IntPtr client, IntPtr state);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_DestroyResultList(IntPtr resultList);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern nuint Everything3_GetResultListViewportCount(IntPtr resultList);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern nuint Everything3_GetResultListCount(IntPtr resultList);

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nuint Everything3_GetResultFullPathNameW(IntPtr resultList, nuint resultIndex, [Out] char[] outWbuf, nuint wbufSizeInWchars);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern ulong Everything3_GetResultSize(IntPtr resultList, nuint resultIndex);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern ulong Everything3_GetResultDateModified(IntPtr resultList, nuint resultIndex);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_IsFolderResult(IntPtr resultList, nuint resultIndex);

    public EverythingSearchProvider(string instanceName = "QuickFind")
    {
        _instanceName = instanceName;
    }

    public bool TryConnect()
    {
        try
        {
            EnsureConnected();
            return IsConnected;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Minimum number of index entries before the Everything index counts as usable.
    /// An empty index still answers with the volume roots (C:\, D:\), so a result count of
    /// 0-2 means "nothing is indexed" and the native provider must take over.
    /// </summary>
    public const int MinimumUsefulIndexItems = 64;

    /// <summary>
    /// Total number of entries in the connected Everything index (0 when the index is empty
    /// or the backend is not reachable).
    /// </summary>
    public int GetTotalIndexedItems()
    {
        try
        {
            EnsureConnected();
            if (_client == IntPtr.Zero) return 0;

            lock (_lock)
            {
                IntPtr searchState = Everything3_CreateSearchState();
                if (searchState == IntPtr.Zero) return 0;
                try
                {
                    // SetSearchTextW / SetSearchViewportCount are declared as BOOL but the 1.5 SDK
                    // returns FALSE even when the value was applied. Treating that as a failure made
                    // every Everything query come back empty (the search itself still ran).
                    Everything3_SetSearchTextW(searchState, string.Empty);
                    Everything3_SetSearchViewportCount(searchState, 1);

                    IntPtr resultList = Everything3_Search(_client, searchState);
                    if (resultList == IntPtr.Zero) return 0;
                    try
                    {
                        nuint count = Everything3_GetResultListCount(resultList);
                        return count > int.MaxValue ? int.MaxValue : (int)count;
                    }
                    finally
                    {
                        Everything3_DestroyResultList(resultList);
                    }
                }
                finally
                {
                    Everything3_DestroySearchState(searchState);
                }
            }
        }
        catch (DllNotFoundException) { return 0; }
        catch (EntryPointNotFoundException) { return 0; }
        catch (BadImageFormatException) { return 0; }
    }

    /// <summary>
    /// Returns true if Everything is connected and holds a usable index.
    /// An empty Everything database (e.g. 380 bytes without NTFS/service access)
    /// accepts IPC connections and only answers with the volume roots, so the result
    /// count is checked instead of the connectivity alone.
    /// </summary>
    public bool HasIndexedItems()
    {
        return GetTotalIndexedItems() >= MinimumUsefulIndexItems;
    }

    /// <summary>
    /// Drops the IPC client so the next query connects to the current backend process.
    /// Required after the backend was restarted.
    /// </summary>
    public void ResetConnection()
    {
        lock (_lock)
        {
            if (_client == IntPtr.Zero) return;
            try { Everything3_DestroyClient(_client); } catch { }
            _client = IntPtr.Zero;
        }
    }

    private void EnsureConnected()
    {
        lock (_lock)
        {
            if (_client == IntPtr.Zero)
            {
                _client = Everything3_ConnectW(_instanceName);
            }
        }
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            try
            {
                EnsureConnected();
                if (_client == IntPtr.Zero) return Array.Empty<SearchResultItem>();

                lock (_lock)
                {
                    if (cancellationToken.IsCancellationRequested) return Array.Empty<SearchResultItem>();

                    IntPtr searchState = Everything3_CreateSearchState();
                    if (searchState == IntPtr.Zero) return Array.Empty<SearchResultItem>();

                    try
                    {
                        // These two setters report FALSE from the 1.5 SDK even when applied.
                        Everything3_SetSearchTextW(searchState, query);
                        Everything3_SetSearchViewportCount(searchState, (nuint)Math.Max(maxResults * 10, 200));
                        // Do not add a property request here: with a property request attached the
                        // 1.5 SDK returns 0 from Everything3_GetResultFullPathNameW, which silently
                        // dropped every result (pathLen == 0 -> continue).

                        IntPtr resultList = Everything3_Search(_client, searchState);
                        if (resultList == IntPtr.Zero) return Array.Empty<SearchResultItem>();

                        try
                        {
                            nuint count = Everything3_GetResultListViewportCount(resultList);
                            var results = new List<SearchResultItem>((int)Math.Min(count, (nuint)Math.Max(maxResults * 10, 200)));
                            char[] pathBuf = new char[32768];

                            for (nuint i = 0; i < count && results.Count < Math.Max(maxResults * 10, 200); i++)
                            {
                                if (cancellationToken.IsCancellationRequested) break;

                                nuint pathLen = Everything3_GetResultFullPathNameW(resultList, i, pathBuf, (nuint)pathBuf.Length);
                                if (pathLen == 0 || pathLen > (nuint)pathBuf.Length)
                                    continue;

                                string fullPath = new string(pathBuf, 0, (int)pathLen);
                                // Everything3_GetResultNameW / GetResultPathW return 0 without a
                                // property request (which in turn breaks GetResultFullPathNameW),
                                // so the file name is taken from the full path.
                                string name = Path.GetFileName(fullPath);
                                if (string.IsNullOrEmpty(name)) name = fullPath;
                                bool isFolder = Everything3_IsFolderResult(resultList, i);

                                // Everything orders by its own rules and knows nothing about
                                // "KMA" vs "isWeakMap.js"; apply the shared filename relevance
                                // scorer so both providers rank the same way.
                                var tokens = QuickFind.ApplicationCore.Services.NameMatchScorer.Tokenize(query);
                                int relevance = QuickFind.ApplicationCore.Services.NameMatchScorer.Score(
                                    name, fullPath, tokens, query, isFolder);
                                if (relevance <= 0) continue;

                                DateTime? modified = null;
                                try
                                {
                                    ulong ft = Everything3_GetResultDateModified(resultList, i);
                                    if (ft > 0 && ft < ulong.MaxValue)
                                        modified = DateTime.FromFileTime((long)ft);
                                }
                                catch { }

                                results.Add(new SearchResultItem
                                {
                                    Title = name,
                                    Subtitle = fullPath,
                                    FullPath = fullPath,
                                    Type = isFolder ? SearchResultType.Folder : SearchResultType.File,
                                    FileSize = Everything3_GetResultSize(resultList, i),
                                    DateModified = modified,
                                    Score = relevance + UsageTracker.Instance.GetFrequencyBoost(fullPath)
                                });
                            }
                            return results.OrderByDescending(r => r.Score).Take(maxResults).ToList();
                        }
                        finally
                        {
                            Everything3_DestroyResultList(resultList);
                        }
                    }
                    finally
                    {
                        Everything3_DestroySearchState(searchState);
                    }
                }
            }
            catch (DllNotFoundException) { return Array.Empty<SearchResultItem>(); }
            catch (EntryPointNotFoundException) { return Array.Empty<SearchResultItem>(); }
            catch (BadImageFormatException) { return Array.Empty<SearchResultItem>(); }
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<SearchResultItem>> SearchMultiAsync(
        IReadOnlyList<string> queries,
        IReadOnlyCollection<string>? allowedExtensions,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        int limit = Math.Max(1, maxResults);
        var clauses = queries
            .Where(q => !string.IsNullOrWhiteSpace(q))
            .Select(q => q.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (clauses.Count == 0)
        {
            clauses.Add(string.Empty);
        }

        var combined = new Dictionary<string, SearchResultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (string clause in clauses)
        {
            var results = await SearchAsync(clause, Math.Max(limit * 4, 200), cancellationToken);
            foreach (var result in results)
            {
                if (allowedExtensions is { Count: > 0 } &&
                    result.Type == SearchResultType.File &&
                    !allowedExtensions.Contains(Path.GetExtension(result.FullPath)))
                {
                    continue;
                }

                if (!combined.TryGetValue(result.FullPath, out var existing) || result.Score > existing.Score)
                {
                    combined[result.FullPath] = result;
                }
            }

            if (cancellationToken.IsCancellationRequested || combined.Count >= limit * 2)
            {
                break;
            }
        }

        return combined.Values
            .OrderByDescending(result => result.Score)
            .Take(limit)
            .ToList();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_client != IntPtr.Zero)
            {
                Everything3_DestroyClient(_client);
                _client = IntPtr.Zero;
            }
        }
    }
}
