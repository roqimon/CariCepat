using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using System.Runtime.InteropServices;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;

namespace QuickFind.SearchProviders.Documents;

public sealed class CachedDocumentEntry
{
    public string FullPath { get; set; } = "";
    public DateTime LastWriteTimeUtc { get; set; }
    public long FileSize { get; set; }
    public DocumentContent Content { get; set; } = new();
}

/// <summary>Single-worker incremental content index. Legacy production cache is never overwritten.</summary>
public sealed class BackgroundContentIndexer : IDisposable
{
    private readonly string _cacheFilePath;
    private readonly ConcurrentDictionary<string, CachedDocumentEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _runLock = new();
    private readonly SqliteDocumentStore _store;
    private readonly string? _legacyFilePath;
    private string _stage = "Mengindeks di latar belakang…";
    public string CurrentStage => Volatile.Read(ref _stage);
    private readonly SemaphoreSlim _worker = new(1, 1);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, long> _pendingWatcherPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Threading.Timer _watcherDebounceTimer;
    private readonly ManualResetEventSlim _watcherIdle = new(true);
    private string[] _watchedRoots = Array.Empty<string>();
    private int _watcherProcessing;
    private CancellationTokenSource? _runCts;
    private Task _runTask = Task.CompletedTask;
    private int _isRunning;

    private bool _disposed;
    private int _windowsBackgroundMode;
    public bool IsWindowsBackgroundModeActive => Volatile.Read(ref _windowsBackgroundMode) == 1;
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);
    public int CachedCount => _cache.Count;
    public bool IsRunning => Volatile.Read(ref _isRunning) == 1;
    public IReadOnlyDictionary<string, string> Errors => _errors;
    public event Action? IndexUpdated;

    public BackgroundContentIndexer(string? cacheFilePath = null, string? legacyFilePath = null)
    {
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickFind", "Data");
        _cacheFilePath = Path.GetFullPath(cacheFilePath ?? Path.Combine(data, "content_index.v3.sqlite"));
        _legacyFilePath = legacyFilePath ?? (cacheFilePath == null ? Path.Combine(data, "content_index.v2.json") : null);
        Directory.CreateDirectory(Path.GetDirectoryName(_cacheFilePath)!);
        _store = new SqliteDocumentStore(_cacheFilePath);
        foreach (var entry in _store.LoadMetadata()) _cache[entry.FullPath] = entry;
        _watcherDebounceTimer = new System.Threading.Timer(_ => ProcessPendingWatcherQueue(), null, Timeout.Infinite, Timeout.Infinite);
    }

    private void Persist(CachedDocumentEntry entry, CancellationToken token)
    {
        _store.Put(entry, token);
        // Only lightweight fingerprints stay resident; source text remains in SQLite.
        _cache[entry.FullPath] = new CachedDocumentEntry {
            FullPath = entry.FullPath, FileSize = entry.FileSize, LastWriteTimeUtc = entry.LastWriteTimeUtc,
            Content = new DocumentContent { ExtractorVersion = entry.Content.ExtractorVersion }
        };
    }

    private void ImportLegacy(CancellationToken token)
    {
        if (_legacyFilePath == null || !File.Exists(_legacyFilePath) || _store.LegacyImportFinished()) return;
        Volatile.Write(ref _stage, "Memindahkan indeks lama ke penyimpanan disk…");
        try
        {
            using var stream = new FileStream(_legacyFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            var entries = JsonSerializer.DeserializeAsyncEnumerable<CachedDocumentEntry>(stream, cancellationToken: token).GetAsyncEnumerator(token);
            int count = 0;
            try
            {
                while (entries.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                {
                    token.ThrowIfCancellationRequested(); var entry = entries.Current;
                    if (entry == null || string.IsNullOrWhiteSpace(entry.FullPath) || entry.Content.ExtractorVersion != DocumentTextExtractor.Version) continue;
                    if (HasCurrentEntry(entry.FullPath) || !IsCurrent(entry)) continue;
                    Persist(entry, token);
                    YieldToForeground(token, 20);
                    if (++count % 50 == 0) IndexUpdated?.Invoke();
                }
            }
            finally { entries.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            _store.MarkLegacyImportFinished();
            _errors.TryRemove(_legacyFilePath, out _);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _errors[_legacyFilePath] = "Impor indeks lama: " + ex.Message; }
        Volatile.Write(ref _stage, "Mengindeks di latar belakang…");
    }

    public void StartBackgroundIndexing(IEnumerable<string> folders, CancellationToken cancellationToken = default)
    {
        var roots = folders.Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f)).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        lock (_runLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _runCts?.Cancel();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _runCts = cts;
            Volatile.Write(ref _isRunning, 1);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _runTask = completion.Task;
            var thread = new Thread(() =>
            {
                bool backgroundMode = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), 0x10000);
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    IndexFolders(roots, cts, backgroundMode);
                    completion.TrySetResult();
                }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally
                {
                    if (backgroundMode) SetThreadPriority(GetCurrentThread(), 0x20000);
                }
            }) { IsBackground = true, Name = "QuickFind low-priority content index", Priority = ThreadPriority.BelowNormal };
            thread.Start();
            ConfigureWatchers(roots);
        }
    }

    public void StopBackgroundIndexing()
    {
        lock (_runLock)
        {
            _runCts?.Cancel();
            ClearWatchers();
        }
    }

    private void IndexFolders(string[] roots, CancellationTokenSource cts, bool windowsBackgroundMode)
    {
        bool acquired = false;
        int changed = 0;
        bool enumerationFailed = false;
        int visited = 0;
        var token = cts.Token;
        try
        {
            _worker.Wait(token);
            acquired = true;
            Volatile.Write(ref _windowsBackgroundMode, windowsBackgroundMode ? 1 : 0);
            ImportLegacy(token);
            foreach (string file in ContentCandidateEnumerator.Enumerate(roots, Array.Empty<string>(), token,
                (path, error) => { _errors[path] = error; enumerationFailed = true; }))
            {
                token.ThrowIfCancellationRequested();
                if (++visited % 64 == 0) YieldToForeground(token, 15);
                if (file.Equals(_cacheFilePath, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (_cache.TryGetValue(file, out var old) && old.LastWriteTimeUtc == info.LastWriteTimeUtc &&
                        old.FileSize == info.Length && old.Content.ExtractorVersion == DocumentTextExtractor.Version) continue;
                    DateTime stamp = info.LastWriteTimeUtc;
                    long size = info.Length;
                    YieldToForeground(token, 25);
                    var elapsed = Stopwatch.StartNew();
                    var content = DocumentTextExtractor.Extract(file, token);
                    info.Refresh();
                    if (info.LastWriteTimeUtc != stamp || info.Length != size)
                        throw new IOException("Dokumen berubah saat diekstrak; akan dicoba ulang.");
                    var entry = new CachedDocumentEntry {
                        FullPath = file, LastWriteTimeUtc = stamp, FileSize = size, Content = content
                    };
                    Persist(entry, token);
                    _errors.TryRemove(file, out _);
                    if (++changed % 100 == 0) IndexUpdated?.Invoke();
                    YieldToForeground(token, (int)Math.Clamp(elapsed.ElapsedMilliseconds / 2, 25, 250));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _errors[file] = ex.Message; }
            }
            // Missing/offline roots do not justify deleting their entries. Searches filter active roots.
            foreach (var entry in _cache)
                if (!enumerationFailed && roots.Any(r => IsPathWithinFolder(entry.Key, r)) && !File.Exists(entry.Key))
                    { _store.Remove(entry.Key); if (_cache.TryRemove(entry.Key, out _)) changed++; }

            IndexUpdated?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {

        }
        catch (Exception ex) { _errors["indexer"] = ex.Message; }
        finally
        {
            if (acquired) { Volatile.Write(ref _windowsBackgroundMode, 0); _worker.Release(); }
            lock (_runLock)
            {
                if (ReferenceEquals(_runCts, cts)) { _runCts = null; Volatile.Write(ref _isRunning, 0); }
                cts.Dispose();
            }
        }
    }

    private static void YieldToForeground(CancellationToken token, int milliseconds)
    {
        if (token.WaitHandle.WaitOne(milliseconds)) token.ThrowIfCancellationRequested();
    }

    public static bool IsPathWithinFolder(string path, string folder)
    {
        string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(path);
        return full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public IReadOnlyList<SearchResultItem> SearchCachedContent(string keyword, int maxResults = 25,
        IReadOnlyCollection<string>? activeFolders = null, CancellationToken cancellationToken = default)
    {
        var results = new List<SearchResultItem>();
        if (string.IsNullOrWhiteSpace(keyword) || maxResults <= 0) return results;
        var parsed = ContentQueryEvaluator.Parse(keyword);
        int collectCap = Math.Max(maxResults * 2, maxResults);

        foreach (var (entry, bm25) in _store.CandidatesForQuery(parsed, activeFolders, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (activeFolders != null && !activeFolders.Any(f => IsPathWithinFolder(entry.FullPath, f))) continue;
            if (!IsCurrent(entry)) continue;
            var content = _store.LoadContent(entry.FullPath);
            var eval = ContentQueryEvaluator.Evaluate(content, parsed, Path.GetFileName(entry.FullPath), bm25, cancellationToken);
            if (eval == null) continue;
            results.Add(FullTextDocumentSearchProvider.CreateResult(entry.FullPath, eval));
            if (results.Count >= collectCap) break;
        }
        return results.OrderByDescending(r => r.Score).ThenByDescending(r => r.MatchCount).Take(maxResults).ToList();
    }

    private void ConfigureWatchers(string[] roots)
    {
        if (_disposed) return;
        if (_watchedRoots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase) && _watchers.Count > 0) return;

        ClearWatchers();
        _watchedRoots = roots;

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = 65536,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += (_, e) => EnqueueWatcherPath(e.FullPath);
                watcher.Changed += (_, e) => EnqueueWatcherPath(e.FullPath);
                watcher.Deleted += (_, e) => RemoveWatchedPath(e.FullPath);
                watcher.Renamed += (_, e) => { RemoveWatchedPath(e.OldFullPath); EnqueueWatcherPath(e.FullPath); };
                watcher.Error += (_, _) =>
                {
                    lock (_runLock)
                    {
                        if (!_disposed && _watchedRoots.Length > 0 && !IsRunning)
                            StartBackgroundIndexing(_watchedRoots);
                    }
                };
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch { }
        }
    }

    private void ClearWatchers()
    {
        _watcherDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _pendingWatcherPaths.Clear();
        foreach (var watcher in _watchers)
        {
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { }
        }
        _watchers.Clear();
        _watchedRoots = Array.Empty<string>();
    }

    private void EnqueueWatcherPath(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path)) return;
        if (path.Equals(_cacheFilePath, StringComparison.OrdinalIgnoreCase)) return;
        string ext = Path.GetExtension(path);
        if (!DocumentTextExtractor.IsSupportedForContentSearch(ext)) return;
        if (ContentCandidateEnumerator.ShouldSkipPath(path)) return;

        _pendingWatcherPaths[path] = Environment.TickCount64;
        try { _watcherDebounceTimer.Change(900, Timeout.Infinite); } catch { }
    }

    private void RemoveWatchedPath(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path)) return;
        _pendingWatcherPaths.TryRemove(path, out _);
        if (!_worker.Wait(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (_disposed) return;
            if (_cache.TryRemove(path, out _))
            {
                try { _store.Remove(path); IndexUpdated?.Invoke(); } catch { }
            }
            else if (Directory.Exists(path) || !Path.HasExtension(path))
            {
                var victims = _cache.Keys.Where(k => IsPathWithinFolder(k, path)).ToList();
                if (victims.Count > 0)
                {
                    foreach (string victim in victims)
                    {
                        if (_cache.TryRemove(victim, out _))
                        {
                            try { _store.Remove(victim); } catch { }
                        }
                    }
                    IndexUpdated?.Invoke();
                }
            }
        }
        finally
        {
            _worker.Release();
        }
    }

    private void ProcessPendingWatcherQueue()
    {
        if (_disposed || _pendingWatcherPaths.IsEmpty) return;
        if (Interlocked.Exchange(ref _watcherProcessing, 1) != 0) return;
        _watcherIdle.Reset();

        var thread = new Thread(() =>
        {
            bool backgroundMode = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), 0x10000);
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                if (_disposed || !_worker.Wait(TimeSpan.FromSeconds(5))) return;
                try
                {
                    Volatile.Write(ref _windowsBackgroundMode, backgroundMode ? 1 : 0);
                    int updated = 0;
                    foreach (string path in _pendingWatcherPaths.Keys.ToArray())
                    {
                        if (_disposed) break;
                        if (!_pendingWatcherPaths.TryRemove(path, out _)) continue;
                        if (!File.Exists(path) || !DocumentTextExtractor.IsSupportedForContentSearch(Path.GetExtension(path))) continue;
                        try
                        {
                            var info = new FileInfo(path);
                            if (_cache.TryGetValue(path, out var old) && old.LastWriteTimeUtc == info.LastWriteTimeUtc &&
                                old.FileSize == info.Length && old.Content.ExtractorVersion == DocumentTextExtractor.Version)
                                continue;
                            var content = DocumentTextExtractor.Extract(path, CancellationToken.None);
                            info.Refresh();
                            var entry = new CachedDocumentEntry
                            {
                                FullPath = path,
                                LastWriteTimeUtc = info.LastWriteTimeUtc,
                                FileSize = info.Length,
                                Content = content
                            };
                            Persist(entry, CancellationToken.None);
                            _errors.TryRemove(path, out _);
                            updated++;
                        }
                        catch (Exception ex) { _errors[path] = ex.Message; }
                    }
                    if (updated > 0 && !_disposed) IndexUpdated?.Invoke();
                }
                finally
                {
                    Volatile.Write(ref _windowsBackgroundMode, 0);
                    _worker.Release();
                }
            }
            catch { }
            finally
            {
                if (backgroundMode) SetThreadPriority(GetCurrentThread(), 0x20000);
                Interlocked.Exchange(ref _watcherProcessing, 0);
                _watcherIdle.Set();
                if (!_disposed && !_pendingWatcherPaths.IsEmpty)
                {
                    try { _watcherDebounceTimer.Change(900, Timeout.Infinite); } catch { }
                }
            }
        }) { IsBackground = true, Name = "QuickFind watcher content sync", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    public bool HasCurrentEntry(string path) => _cache.TryGetValue(path, out var entry) && IsCurrent(entry);

    public DocumentContent? TryLoadCurrentContent(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !HasCurrentEntry(path)) return null;
        try { return _store.LoadContent(path); }
        catch { return null; }
    }

    private static bool IsCurrent(CachedDocumentEntry entry)
    {
        try
        {
            var info = new FileInfo(entry.FullPath);
            return info.Exists && info.LastWriteTimeUtc == entry.LastWriteTimeUtc && info.Length == entry.FileSize &&
                entry.Content.ExtractorVersion == DocumentTextExtractor.Version;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        Task task;
        lock (_runLock)
        {
            if (_disposed) return;
            _disposed = true;
            _runCts?.Cancel();
            ClearWatchers();
            task = _runTask;
        }
        using var timerDone = new ManualResetEvent(false);
        if (_watcherDebounceTimer.Dispose(timerDone))
            timerDone.WaitOne(TimeSpan.FromSeconds(2));
        _watcherIdle.Wait(TimeSpan.FromSeconds(5));
        _watcherIdle.Dispose();
        task.GetAwaiter().GetResult();
        // Superseded scans can still be exiting; acquiring the worker ensures persistence is complete.
        _worker.Wait();
        _worker.Release(); // Every document is already committed in its own SQLite transaction.
    }
}
