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

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nuint Everything3_GetResultFullPathNameW(IntPtr resultList, nuint resultIndex, [Out] char[] outWbuf, nuint wbufSizeInWchars);

    [DllImport(DLL_NAME, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nuint Everything3_GetResultFileNameW(IntPtr resultList, nuint resultIndex, [Out] char[] outWbuf, nuint wbufSizeInWchars);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern ulong Everything3_GetResultSize(IntPtr resultList, nuint resultIndex);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern ulong Everything3_GetResultDateModified(IntPtr resultList, nuint resultIndex);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_AddSearchPropertyRequest(IntPtr state, uint propertyId);

    [DllImport(DLL_NAME, SetLastError = true)]
    private static extern bool Everything3_IsFolderResult(IntPtr resultList, nuint resultIndex);

    private const uint Everything3PropertyDateModified = 4;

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
    /// Returns true if Everything is connected and has at least one indexed item.
    /// An empty Everything database (e.g. 380 bytes without NTFS/service access)
    /// accepts IPC connections but returns zero results.
    /// </summary>
    public bool HasIndexedItems()
    {
        try
        {
            EnsureConnected();
            if (_client == IntPtr.Zero) return false;

            lock (_lock)
            {
                IntPtr searchState = Everything3_CreateSearchState();
                if (searchState == IntPtr.Zero) return false;
                try
                {
                    if (!Everything3_SetSearchTextW(searchState, string.Empty) ||
                        !Everything3_SetSearchViewportCount(searchState, 1))
                    {
                        return false;
                    }

                    IntPtr resultList = Everything3_Search(_client, searchState);
                    if (resultList == IntPtr.Zero) return false;
                    try
                    {
                        return Everything3_GetResultListViewportCount(resultList) > 0;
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
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        catch (BadImageFormatException) { return false; }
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
                        if (!Everything3_SetSearchTextW(searchState, query) ||
                            !Everything3_SetSearchViewportCount(searchState, (nuint)Math.Max(maxResults * 10, 200)))
                        {
                            return Array.Empty<SearchResultItem>();
                        }
                        try { Everything3_AddSearchPropertyRequest(searchState, Everything3PropertyDateModified); } catch { }

                        IntPtr resultList = Everything3_Search(_client, searchState);
                        if (resultList == IntPtr.Zero) return Array.Empty<SearchResultItem>();

                        try
                        {
                            nuint count = Everything3_GetResultListViewportCount(resultList);
                            var results = new List<SearchResultItem>((int)Math.Min(count, (nuint)Math.Max(maxResults * 10, 200)));
                            char[] pathBuf = new char[32768];
                            char[] nameBuf = new char[1024];

                            for (nuint i = 0; i < count && results.Count < Math.Max(maxResults * 10, 200); i++)
                            {
                                if (cancellationToken.IsCancellationRequested) break;

                                nuint pathLen = Everything3_GetResultFullPathNameW(resultList, i, pathBuf, (nuint)pathBuf.Length);
                                nuint nameLen = Everything3_GetResultFileNameW(resultList, i, nameBuf, (nuint)nameBuf.Length);
                                if (pathLen == 0 || pathLen > (nuint)pathBuf.Length || nameLen > (nuint)nameBuf.Length)
                                    continue;

                                string fullPath = new string(pathBuf, 0, (int)pathLen);
                                string name = new string(nameBuf, 0, (int)nameLen);
                                bool isFolder = Everything3_IsFolderResult(resultList, i);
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
                                    Score = 50 + UsageTracker.Instance.GetFrequencyBoost(fullPath)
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
