using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;
using QuickFind.LocalData;

namespace QuickFind.SearchProviders.Native;

public class NativeFileSearchProvider : IFileSearchProvider, IDisposable
{
    public string Name => "NativeFileSearch";

    private struct IndexItem
    {
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsDirectory { get; set; }
        public DateTime LastModified { get; set; }

        public IndexItem()
        {
            Name = string.Empty;
            FullPath = string.Empty;
        }
    }

    private readonly List<IndexItem> _items = new();
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly IReadOnlyList<string>? _configuredRoots;
    private int _indexingStarted;
    private bool _disposed;
    private volatile bool _isIndexingComplete = false;
    public bool IsIndexingComplete => _isIndexingComplete;
    public bool IsIndexingStarted => Volatile.Read(ref _indexingStarted) != 0;
    public event Action? IndexingCompleted;
    public event Action<int>? IndexingProgress;

    public NativeFileSearchProvider(IEnumerable<string>? roots = null, bool startIndexing = true)
    {
        _configuredRoots = roots?.Where(root => !string.IsNullOrWhiteSpace(root)).ToList();
        if (startIndexing)
            StartIndexing();
    }

    public void StartIndexing(IEnumerable<string>? roots = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.Exchange(ref _indexingStarted, 1) != 0) return;

        var requestedRoots = (roots ?? _configuredRoots ?? GetDefaultRoots())
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root =>
            {
                try { return Path.GetFullPath(root); }
                catch { return null; }
            })
            .Where(root => root != null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var selectedRoots = requestedRoots
            .Where(root => !requestedRoots.Any(other =>
                !root.Equals(other, StringComparison.OrdinalIgnoreCase) &&
                IsPathWithinRoot(root, other)))
            .ToList();

        _ = Task.Factory.StartNew(
            () => BuildInitialIndex(selectedRoots),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void BuildInitialIndex(IReadOnlyList<string> roots)
    {
        try
        {
            using var background = new QuickFind.SearchProviders.BackgroundWorkScope();
            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (var root in roots)
            {
                if (!Directory.Exists(root)) continue;

                var stack = new Stack<string>();
                stack.Push(root);

                // Setup watcher for dynamic updates
                try
                {
                    var watcher = new FileSystemWatcher(root)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    };
                    watcher.Created += OnFileSystemChanged;
                    watcher.Deleted += OnFileSystemDeleted;
                    watcher.Renamed += OnFileSystemRenamed;
                    watcher.EnableRaisingEvents = true;
                    _watchers.Add(watcher);
                }
                catch { }

                while (stack.Count > 0)
                {
                    if (_cts.IsCancellationRequested) return;

                    string current = stack.Pop();
                    var batch = new List<IndexItem>();
                    try
                    {
                        foreach (var dir in Directory.EnumerateDirectories(current, "*", enumOptions))
                        {
                            string dirName = Path.GetFileName(dir);
                            if (dirName.StartsWith("$") || dirName.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
                                continue;

                            var item = new IndexItem
                            {
                                Name = dirName,
                                FullPath = dir,
                                IsDirectory = true
                            };
                            batch.Add(item);

                            stack.Push(dir);
                        }

                        foreach (var file in Directory.EnumerateFiles(current, "*", enumOptions))
                        {
                            batch.Add(new IndexItem
                            {
                                Name = Path.GetFileName(file),
                                FullPath = file,
                                IsDirectory = false
                            });
                        }
                    }
                    catch { }

                    if (batch.Count > 0)
                    {
                        int indexedCount;
                        _lock.EnterWriteLock();
                        try
                        {
                            _items.AddRange(batch);
                            indexedCount = _items.Count;
                        }
                        finally
                        {
                            _lock.ExitWriteLock();
                        }
                        IndexingProgress?.Invoke(indexedCount);
                    }
                }
            }

            _lock.EnterWriteLock();
            try
            {
                _isIndexingComplete = true;
            }
            finally
            {
                _lock.ExitWriteLock();
            }
            IndexingCompleted?.Invoke();
        }
        catch { }
    }

    private List<string> GetDefaultRoots()
    {
        var roots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };

        // Add all fixed drives (e.g. C:\, D:\)
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    if (!drive.RootDirectory.FullName.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                    {
                        roots.Add(drive.RootDirectory.FullName);
                    }
                }
            }
        }
        catch { }

        return roots.Distinct().ToList();
    }

    private static bool IsPathWithinRoot(string path, string root)
    {
        string normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private void OnFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        _lock.EnterWriteLock();
        try
        {
            _items.RemoveAll(x => x.FullPath.Equals(e.FullPath, StringComparison.OrdinalIgnoreCase));
            _items.Add(new IndexItem
            {
                Name = e.Name != null ? Path.GetFileName(e.Name) : Path.GetFileName(e.FullPath),
                FullPath = e.FullPath,
                IsDirectory = Directory.Exists(e.FullPath)
            });
        }
        catch { }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void OnFileSystemDeleted(object sender, FileSystemEventArgs e)
    {
        _lock.EnterWriteLock();
        try
        {
            _items.RemoveAll(x => x.FullPath.Equals(e.FullPath, StringComparison.OrdinalIgnoreCase) ||
                                  x.FullPath.StartsWith(e.FullPath + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch { }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private void OnFileSystemRenamed(object sender, RenamedEventArgs e)
    {
        bool reindexSubtree = false;
        _lock.EnterWriteLock();
        try
        {
            string oldRoot = e.OldFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string newRoot = e.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string oldPrefix = oldRoot + Path.DirectorySeparatorChar;
            string newPrefix = newRoot + Path.DirectorySeparatorChar;
            bool isDirectory = Directory.Exists(e.FullPath);
            var movedItems = _items
                .Where(item => item.FullPath.Equals(e.OldFullPath, StringComparison.OrdinalIgnoreCase) ||
                               (isDirectory && item.FullPath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)))
                .Select(item => new IndexItem
                {
                    FullPath = item.FullPath.Equals(e.OldFullPath, StringComparison.OrdinalIgnoreCase)
                        ? e.FullPath
                        : newPrefix + item.FullPath[oldPrefix.Length..],
                    Name = item.FullPath.Equals(e.OldFullPath, StringComparison.OrdinalIgnoreCase)
                        ? Path.GetFileName(newRoot)
                        : Path.GetFileName(newPrefix + item.FullPath[oldPrefix.Length..]),
                    IsDirectory = item.IsDirectory,
                    LastModified = item.LastModified
                })
                .ToList();

            _items.RemoveAll(item =>
                item.FullPath.Equals(e.OldFullPath, StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.Equals(e.FullPath, StringComparison.OrdinalIgnoreCase) ||
                item.FullPath.StartsWith(newPrefix, StringComparison.OrdinalIgnoreCase));
            _items.AddRange(movedItems);

            reindexSubtree = movedItems.Count == 0 && isDirectory;
        }
        catch { }
        finally
        {
            _lock.ExitWriteLock();
        }

        if (reindexSubtree)
            _ = Task.Run(() => ReindexSubtree(e.FullPath));
    }

    private void ReindexSubtree(string root)
    {
        var discovered = new List<IndexItem>();
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0 && !_cts.IsCancellationRequested)
        {
            string current = stack.Pop();
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(current, "*", options))
                {
                    stack.Push(directory);
                    discovered.Add(new IndexItem { Name = Path.GetFileName(directory), FullPath = directory, IsDirectory = true });
                }
                foreach (string file in Directory.EnumerateFiles(current, "*", options))
                    discovered.Add(new IndexItem { Name = Path.GetFileName(file), FullPath = file });
            }
            catch
            {
                // Continue with other accessible children if a directory changes during traversal.
            }
        }

        if (_cts.IsCancellationRequested || !Directory.Exists(root)) return;
        discovered.Add(new IndexItem { Name = Path.GetFileName(root), FullPath = root, IsDirectory = true });
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        _lock.EnterWriteLock();
        try
        {
            _items.RemoveAll(item => item.FullPath.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                                     item.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            _items.AddRange(discovered);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        return SearchAsync(query, null, maxResults, cancellationToken);
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        string query, 
        IReadOnlyCollection<string>? allowedExtensions, 
        int maxResults, 
        CancellationToken cancellationToken = default)
    {
        return SearchMultiAsync(new[] { query }, allowedExtensions, maxResults, cancellationToken);
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchMultiAsync(
        IReadOnlyList<string> queries,
        IReadOnlyCollection<string>? allowedExtensions,
        int maxResults,
        CancellationToken cancellationToken = default)
    {
        // Parse tiap query clause menjadi token array (AND tokens per clause)
        var orClauses = new List<string[]>();
        foreach (var q in queries)
        {
            if (string.IsNullOrWhiteSpace(q)) continue;
            var t = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (t.Length > 0)
            {
                orClauses.Add(t);
            }
        }

        var matches = new List<SearchResultItem>();

        _lock.EnterReadLock();
        try
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested) break;

                var item = _items[i];

                // Jika ada filter ekstensi (misal .pdf atau kumpulan .doc/.docx), validasi sebelum hitung skor
                if (allowedExtensions != null && allowedExtensions.Count > 0)
                {
                    if (item.IsDirectory) continue;
                    string itemExt = Path.GetExtension(item.Name);
                    bool extMatch = false;
                    foreach (var ext in allowedExtensions)
                    {
                        if (itemExt.Equals(ext, StringComparison.OrdinalIgnoreCase))
                        {
                            extMatch = true;
                            break;
                        }
                    }
                    if (!extMatch) continue;
                }

                // Jika tidak ada kata kunci (hanya filter ekstensi atau kosong)
                if (orClauses.Count == 0)
                {
                    matches.Add(new SearchResultItem
                    {
                        Title = item.Name,
                        Subtitle = item.FullPath,
                        FullPath = item.FullPath,
                        Type = item.IsDirectory ? SearchResultType.Folder : SearchResultType.File,
                        Score = (item.IsDirectory ? 60 : 50) + UsageTracker.Instance.GetFrequencyBoost(item.FullPath)
                    });

                    if (matches.Count >= Math.Max(maxResults * 20, 1000)) break;
                    continue;
                }

                // Cek apakah item cocok dengan minimal salah satu OR clause
                bool matchedAnyClause = false;
                int bestScore = 0;
                string nameWithoutExt = Path.GetFileNameWithoutExtension(item.Name);

                for (int c = 0; c < orClauses.Count; c++)
                {
                    var tokens = orClauses[c];
                    bool clauseMatch = true;

                    for (int t = 0; t < tokens.Length; t++)
                    {
                        if (item.Name.IndexOf(tokens[t], StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            clauseMatch = false;
                            break;
                        }
                    }

                    if (clauseMatch)
                    {
                        matchedAnyClause = true;
                        string clauseRaw = queries[c].Trim();

                        int score = 40;
                        // 1. Exact Identik: nama persis sama dengan kata kunci (misal nama "opt" dicari "opt")
                        if (!string.IsNullOrEmpty(clauseRaw) && nameWithoutExt.Equals(clauseRaw, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 200; // Prioritas absolut untuk kata identik persis
                        }
                        // 2. Exact Identik dengan nama lengkap file (termasuk ext)
                        else if (!string.IsNullOrEmpty(clauseRaw) && item.Name.Equals(clauseRaw, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 190;
                        }
                        // 3. Word-Boundary Match: kata utuh di dalam nama file (misal "afs" di "install afs.docx" atau "opt_model")
                        else if (!string.IsNullOrEmpty(clauseRaw) && IsWholeWordMatch(item.Name, clauseRaw))
                        {
                            score = 150;
                        }
                        // 4. Exact clause as prefix (awalan kata/frasa, misal "st a" -> "ST Agustus")
                        else if (!string.IsNullOrEmpty(clauseRaw) && item.Name.StartsWith(clauseRaw, StringComparison.OrdinalIgnoreCase))
                        {
                            score = 130;
                        }
                        // 5. Exact full clause substring match (frasa berurutan di tengah)
                        else if (!string.IsNullOrEmpty(clauseRaw) && item.Name.IndexOf(clauseRaw, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            score = 110;
                        }
                        // 6. Starts with first token (misal token pertama "st" dari "st a")
                        else if (tokens.Length > 0 && item.Name.StartsWith(tokens[0], StringComparison.OrdinalIgnoreCase))
                        {
                            score = 80;
                        }
                        else if (item.IsDirectory)
                        {
                            score = 55;
                        }

                        // Penalti panjang nama agar kata pendek dan tepat sasaran naik ke atas
                        score -= Math.Min(30, item.Name.Length / 4);
                        if (score > bestScore) bestScore = score;
                    }
                }

                if (matchedAnyClause)
                {
                    matches.Add(new SearchResultItem
                    {
                        Title = item.Name,
                        Subtitle = item.FullPath,
                        FullPath = item.FullPath,
                        Type = item.IsDirectory ? SearchResultType.Folder : SearchResultType.File,
                        Score = bestScore + UsageTracker.Instance.GetFrequencyBoost(item.FullPath)
                    });
                }
            }
        }
        finally
        {
            _lock.ExitReadLock();
        }

        var results = matches
            .OrderByDescending(m => m.Score)
            .Take(maxResults)
            .ToList();

        return Task.FromResult<IReadOnlyList<SearchResultItem>>(results);
    }

    private static bool IsWholeWordMatch(string text, string word)
    {
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int endIdx = idx + word.Length;
            bool endOk = endIdx == text.Length || !char.IsLetterOrDigit(text[endIdx]);
            if (startOk && endOk) return true;
            idx += word.Length;
        }
        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        _cts.Cancel();
        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        _watchers.Clear();
        _lock.Dispose();
    }
}
