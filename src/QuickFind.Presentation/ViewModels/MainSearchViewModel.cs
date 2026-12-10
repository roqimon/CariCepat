using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;
using QuickFind.LocalData;
using QuickFind.SearchProviders.Applications;
using QuickFind.SearchProviders.Documents;
using QuickFind.SearchProviders.Native;
using QuickFind.SearchProviders.Network;
using QuickFind.SearchProviders.Settings;

namespace QuickFind.Presentation.ViewModels;

public sealed class MainSearchViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IFileSearchProvider _fileSearchProvider;
    private readonly IFileSearchProvider? _secondaryFileSearchProvider;
    private readonly ApplicationSearchProvider _appProvider;
    private readonly WindowsSettingsSearchProvider _settingsProvider = new();
    private readonly FullTextDocumentSearchProvider _fullTextProvider = new();
    private readonly BackgroundContentIndexer _contentIndexer;
    private readonly CustomFolderSearchProvider _customFolderProvider = new();
    private readonly object _contentIndexRefreshLock = new();
    private readonly object _indexSchedulingLock = new();
    private string? _configuredSharedFolders;
    private IReadOnlyList<string> _contentIndexFolders = Array.Empty<string>();
    private System.Threading.Timer? _contentIndexRefreshTimer;
    private volatile bool _disposed;
    private CancellationTokenSource? _searchCts;

    public string ContentKeyword => string.Join(" ", (QueryText ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Where(t => !(t.StartsWith('.') && t.Length > 1 && !t.Contains('/') && !t.Contains('\\') && !t.Contains('|'))));
    private readonly System.Threading.Timer _incrementalTimer;
    private int _contentErrors;
    private string _queryText = "";
    private string? _lastPublishedQuery;
    public bool IsSearching { get; private set; }
    private string _resultSourceFilter = "Semua";
    public string ResultSourceFilter
    {
        get => _resultSourceFilter;
        set { if (_resultSourceFilter == value) return; _resultSourceFilter = value; OnPropertyChanged(); RefreshSearchResults(); }
    }
    public bool IsContentIndexRunning => _contentIndexer.IsRunning;
    public string ContentIndexState => _contentIndexer.IsRunning ? _contentIndexer.CurrentStage : BackgroundIndexingEnabled ? "Pemantauan latar belakang aktif" : "Indeks dijeda";
    public string ContentIndexSummary => $"{_contentIndexer.CachedCount:N0} dokumen tersimpan • {_contentIndexer.Errors.Count:N0} gagal dibaca • {GetContentIndexFolders().Count} folder";
    public IReadOnlyList<string> ContentFolders => GetContentIndexFolders();
    public IReadOnlyList<KeyValuePair<string, string>> ContentIndexErrors => _contentIndexer.Errors.ToArray();
    public void RefreshIndexPresentation()
    {
        OnPropertyChanged(nameof(IsContentIndexRunning)); OnPropertyChanged(nameof(ContentIndexState));
        OnPropertyChanged(nameof(ContentIndexSummary)); OnPropertyChanged(nameof(ContentIndexErrors));
    }
    private bool _backgroundIndexingEnabled = Services.SettingsService.Current.BackgroundIndexingEnabled;
    public bool BackgroundIndexingEnabled
    {
        get => _backgroundIndexingEnabled;
        set
        {
            lock (_indexSchedulingLock)
            {
                if (_disposed || _backgroundIndexingEnabled == value) return;
                _backgroundIndexingEnabled = value;
                Services.SettingsService.Current.BackgroundIndexingEnabled = value;
                Services.SettingsService.Save(Services.SettingsService.Current);
                if (value) _contentIndexer.StartBackgroundIndexing(GetContentIndexFolders());
                else _contentIndexer.StopBackgroundIndexing();
                OnPropertyChanged(); RefreshIndexPresentation();
            }
        }
    }
    public void StartContentIndex()
    {
        lock (_indexSchedulingLock)
        {
            if (_disposed) return;
            if (!BackgroundIndexingEnabled) BackgroundIndexingEnabled = true;
            else if (!_contentIndexer.IsRunning) _contentIndexer.StartBackgroundIndexing(GetContentIndexFolders());
        }
        RefreshIndexPresentation();
    }
    public void PauseContentIndex() => BackgroundIndexingEnabled = false;
    public void AddContentFolder(string path)
    {
        if (!Directory.Exists(path)) return;
        var folders = (Services.SettingsService.Current.SharedFolders ?? "").Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (!folders.Contains(path, StringComparer.OrdinalIgnoreCase)) folders.Add(path);
        Services.SettingsService.Current.SharedFolders = string.Join(";", folders);
        Services.SettingsService.Save(Services.SettingsService.Current);
        RefreshConfiguredCustomFolders(); RefreshIndexPresentation(); OnPropertyChanged(nameof(ContentFolders));
    }
    public void RemoveContentFolder(string path)
    {
        var folders = (Services.SettingsService.Current.SharedFolders ?? "").Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (folders.RemoveAll(f => f.Equals(path, StringComparison.OrdinalIgnoreCase)) == 0)
        { StatusText = "Folder bawaan tetap aktif; hanya folder tambahan yang dapat dihapus."; return; }
        Services.SettingsService.Current.SharedFolders = string.Join(";", folders);
        Services.SettingsService.Save(Services.SettingsService.Current);
        RefreshConfiguredCustomFolders(); RefreshIndexPresentation(); OnPropertyChanged(nameof(ContentFolders));
    }
    public string QueryText
    {
        get => _queryText;
        set
        {
            if (_queryText != value)
            {
                _queryText = value;
                IsSearching = !string.IsNullOrWhiteSpace(value);
                OnPropertyChanged(nameof(IsSearching));
                OnPropertyChanged();
                CalculatorResultText = TryEvaluateMath(_queryText, out string res) ? $"= {res}" : string.Empty;
                TriggerSearchDebounced();
            }
        }
    }

    private string _calculatorResultText = string.Empty;
    public string CalculatorResultText
    {
        get => _calculatorResultText;
        set
        {
            if (_calculatorResultText != value)
            {
                _calculatorResultText = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCalculatorResult));
            }
        }
    }

    public bool HasCalculatorResult => !string.IsNullOrEmpty(_calculatorResultText);

    public ObservableCollection<ResultItemViewModel> Results { get; } = new();

    private ResultItemViewModel? _selectedResult;
    public ResultItemViewModel? SelectedResult
    {
        get => _selectedResult;
        set
        {
            if (ReferenceEquals(_selectedResult, value)) return;
            _selectedResult = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedResult));
        }
    }

    public bool HasSelectedResult => _selectedResult != null;

    // Toggle Preview Panel (persisted in SettingsService, dapat di-toggle via Ctrl+P)
    private bool _isPreviewVisible = Services.SettingsService.Current.IsPreviewVisible;
    public bool IsPreviewVisible
    {
        get => _isPreviewVisible;
        set
        {
            if (_isPreviewVisible != value)
            {
                _isPreviewVisible = value;
                Services.SettingsService.Current.IsPreviewVisible = value;
                Services.SettingsService.Save(Services.SettingsService.Current);
                OnPropertyChanged();
                OnPropertyChanged(nameof(PreviewToggleText));
            }
        }
    }

    public string PreviewToggleText => IsPreviewVisible ? "Preview: ON" : "Preview: OFF";

    public void TogglePreview()
    {
        IsPreviewVisible = !IsPreviewVisible;
    }

    private string _statusText = "Siap mencari file & aplikasi...";
    public string StatusText
    {
        get => _statusText;
        set
        {
            _statusText = value;
            OnPropertyChanged();
        }
    }

    private string _indexStatsText = "Siap • Indeks aktif";
    public string IndexStatsText
    {
        get => _indexStatsText;
        set
        {
            _indexStatsText = value;
            OnPropertyChanged();
        }
    }

    private string _activeCategoryFilter = "Semua";
    public string ActiveCategoryFilter
    {
        get => _activeCategoryFilter;
        set
        {
            if (_activeCategoryFilter != value)
            {
                _activeCategoryFilter = value;
                OnPropertyChanged();
                TriggerSearchDebounced();
            }
        }
    }

    public MainSearchViewModel(NativeFileSearchProvider fileSearchProvider, ApplicationSearchProvider appProvider)
        : this(fileSearchProvider, appProvider, null, null)
    {
    }

    public MainSearchViewModel(
        IFileSearchProvider fileSearchProvider,
        ApplicationSearchProvider appProvider,
        IFileSearchProvider? secondaryFileSearchProvider = null,
        CustomFolderSearchProvider? customFolderSearchProvider = null,
        BackgroundContentIndexer? contentIndexer = null)
    {
        _contentIndexer = contentIndexer ?? new BackgroundContentIndexer();
        _fileSearchProvider = fileSearchProvider;
        _appProvider = appProvider;
        _secondaryFileSearchProvider = secondaryFileSearchProvider;
        _customFolderProvider = customFolderSearchProvider ?? new CustomFolderSearchProvider();
        _contentIndexFolders = GetContentIndexFolders();
        _contentIndexer.IndexUpdated += ScheduleContentIndexRefresh;
        RebuildConfiguredCustomFolders();
        _fullTextProvider.ExtractionFailed += (_, _) => Interlocked.Increment(ref _contentErrors);
        _incrementalTimer = new System.Threading.Timer(_ =>
        {
            try
            {
                lock (_indexSchedulingLock)
                    if (!_disposed && BackgroundIndexingEnabled && !_contentIndexer.IsRunning)
                        _contentIndexer.StartBackgroundIndexing(Volatile.Read(ref _contentIndexFolders));
            }
            catch (ObjectDisposedException) { }
        }, null, contentIndexer == null ? TimeSpan.FromSeconds(60) : Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(60));
        // Injected indexers are test-owned; production indexing starts without opening Cek isi.
        if (contentIndexer == null && BackgroundIndexingEnabled)
            _contentIndexer.StartBackgroundIndexing(_contentIndexFolders);
    }

    private void RebuildConfiguredCustomFolders()
    {
        string configured = Services.SettingsService.Current.SharedFolders ?? string.Empty;
        if (_configuredSharedFolders == configured) return;
        _configuredSharedFolders = configured;
        var folders = configured
            .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _ = _customFolderProvider.RebuildIndexAsync(folders);
    }

    public void RefreshConfiguredCustomFolders()
    {
        RebuildConfiguredCustomFolders();
        var folders = GetContentIndexFolders();
        lock (_indexSchedulingLock)
        {
            if (!_disposed && !_contentIndexFolders.SequenceEqual(folders, StringComparer.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _contentIndexFolders, folders);
                if (BackgroundIndexingEnabled) _contentIndexer.StartBackgroundIndexing(folders);
                OnPropertyChanged(nameof(ContentFolders));
            }
        }
        RefreshSearchResults();
    }

    public void RefreshSearchResults()
    {
        if (!string.IsNullOrWhiteSpace(QueryText))
            TriggerSearchDebounced();
    }

    private IReadOnlyList<string> GetContentIndexFolders()
    {
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };
        folders.AddRange((Services.SettingsService.Current.SharedFolders ?? string.Empty)
            .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void ScheduleContentIndexRefresh()
    {
        lock (_contentIndexRefreshLock)
        {
            if (_disposed) return;
            _contentIndexRefreshTimer ??= new System.Threading.Timer(_ =>
            {
                App.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed && IsContentIndexingEnabled && !string.IsNullOrWhiteSpace(QueryText))
                        TriggerSearchDebounced();
                });
            }, null, Timeout.Infinite, Timeout.Infinite);
            _contentIndexRefreshTimer.Change(250, Timeout.Infinite);
        }
    }

    private async Task<IReadOnlyList<SearchResultItem>> SearchFilesAsync(
        IReadOnlyList<string> queries,
        IReadOnlyCollection<string>? allowedExtensions,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var nativeTask = _fileSearchProvider.SearchMultiAsync(queries, allowedExtensions, maxResults, cancellationToken);
        if (_secondaryFileSearchProvider == null)
        {
            return await nativeTask;
        }

        var everythingTask = _secondaryFileSearchProvider.SearchMultiAsync(queries, allowedExtensions, maxResults, cancellationToken);
        await Task.WhenAll(nativeTask, everythingTask);

        return nativeTask.Result
            .Concat(everythingTask.Result)
            .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(r => r.Score).First())
            .OrderByDescending(r => r.Score)
            .Take(maxResults)
            .ToList();
    }

    private bool _isContentIndexingEnabled = false;
    public bool IsContentIndexingEnabled
    {
        get => _isContentIndexingEnabled;
        set
        {
            if (!value && ResultSourceFilter == "Isi") ResultSourceFilter = "Semua";
            if (_isContentIndexingEnabled != value)
            {
                _isContentIndexingEnabled = value;
                OnPropertyChanged();
                if (!string.IsNullOrWhiteSpace(QueryText))
                {
                    TriggerSearchDebounced();
                }
            }
        }
    }

    private void TriggerSearchDebounced()
    {
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(40, token); // 40ms Debounce
                if (token.IsCancellationRequested) return;

                var rawQuery = QueryText?.Trim() ?? "";
                if (string.IsNullOrWhiteSpace(rawQuery))
                {
                    App.Current?.Dispatcher.Invoke(() =>
                    {
                        Results.Clear();
                        SelectedResult = null;
                        StatusText = "Ketik untuk mencari file, folder, atau aplikasi...";
                    });
                    return;
                }

                // Mode Full-Text Content Search dikontrol sepenuhnya oleh toggle Cek Isi (IsContentIndexingEnabled)
                bool isContentSearch = IsContentIndexingEnabled && ResultSourceFilter != "Nama";
                string contentKeyword = isContentSearch ? ContentKeyword : "";

                // Cek apakah user ingin filter khusus FOLDER (karakter '\' murni)
                bool folderOnly = !isContentSearch && rawQuery.Contains('\\');

                // Tokenisasi awal untuk mengekstrak filter ekstensi / kategori pintar
                var rawTokens = rawQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                HashSet<string>? allowedExtensions = null;
                string? filterDisplayLabel = null;
                var remainingTokens = new List<string>();

                foreach (var t in rawTokens)
                {
                    string low = t.ToLowerInvariant();
                    // Deteksi awalan titik (misal .excel, .pdf) ATAU keyword kategori eksplisit
                    if (low.StartsWith('.') && low.Length > 1 && !low.Contains('\\') && !low.Contains('/') && !low.Contains('|'))
                    {
                        string extName = low.TrimStart('.');
                        if (extName is "excel" or "xls" or "xlsx" or "sheet")
                        {
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".xlsx", ".xls", ".xlsm", ".xlsb", ".csv" };
                            filterDisplayLabel = "Excel/Spreadsheet";
                        }
                        else if (extName is "word" or "doc" or "docx" or "dokumen")
                        {
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".docx", ".doc", ".rtf" };
                            filterDisplayLabel = "Word/Dokumen";
                        }
                        else if (extName is "ppt" or "pptx" or "powerpoint" or "slide")
                        {
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pptx", ".ppt" };
                            filterDisplayLabel = "PowerPoint";
                        }
                        else if (extName is "gambar" or "foto" or "image" or "img")
                        {
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };
                            filterDisplayLabel = "Gambar/Foto";
                        }
                        else if (extName is "teks" or "txt" or "text")
                        {
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".txt", ".log", ".md" };
                            filterDisplayLabel = "Teks";
                        }
                        else
                        {
                            // Ekstensi spesifik persis (misal .pdf, .csv, .zip)
                            allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { low };
                            filterDisplayLabel = "*" + low;
                        }
                    }
                    else
                    {
                        remainingTokens.Add(t);
                    }
                }

                // Bangun query string tanpa token ekstensi, bersihkan tanda backslash '\'
                string queryCleaned = string.Join(" ", remainingTokens).Replace('\\', ' ').Trim();

                // Parsing cabang OR menggunakan '/', '|', atau kata 'or'
                // Contoh: "afs / firespuression" -> ["afs", "firespuression"]
                // Contoh: "a / b / c" -> ["a", "b", "c"]
                // Contoh: "afs or firespuression" -> ["afs", "firespuression"]
                var orQueries = new List<string>();
                if (!string.IsNullOrWhiteSpace(queryCleaned))
                {
                    // Split berdasarkan '/' atau '|'
                    var slashSplit = queryCleaned.Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var part in slashSplit)
                    {
                        // Split lagi jika di dalam part terdapat kata " or " sebagai pemisah
                        var tokensInPart = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var currentClause = new List<string>();

                        foreach (var w in tokensInPart)
                        {
                            if (w.Equals("or", StringComparison.OrdinalIgnoreCase))
                            {
                                if (currentClause.Count > 0)
                                {
                                    orQueries.Add(string.Join(" ", currentClause));
                                    currentClause.Clear();
                                }
                            }
                            else
                            {
                                currentClause.Add(w);
                            }
                        }

                        if (currentClause.Count > 0)
                        {
                            orQueries.Add(string.Join(" ", currentClause));
                        }
                    }
                }

                if (orQueries.Count == 0 && !string.IsNullOrWhiteSpace(queryCleaned))
                {
                    orQueries.Add(queryCleaned);
                }

                string singleQuery = orQueries.Count > 0 ? orQueries[0] : "";

                var sw = System.Diagnostics.Stopwatch.StartNew();
                Task<IReadOnlyList<SearchResultItem>> appTask;
                Task<IReadOnlyList<SearchResultItem>> fileTask;
                Task<IReadOnlyList<SearchResultItem>> customFolderTask;
                Task<IReadOnlyList<SearchResultItem>> settingsTask;
                Func<CancellationToken, Task<IReadOnlyList<SearchResultItem>>> startContentSearch =
                    _ => Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

                if (isContentSearch)
                {
                    // Start full-text work only after the fast name-search results have been published.
                    startContentSearch = contentToken => Task.Run(async () =>
                    {
                        // A short incremental query must not scan the complete text corpus while
                        // the user is still typing; filename results remain immediate.
                        if (DocumentMatcher.Normalize(contentKeyword).EnumerateRunes().Count() < 3)
                            return (IReadOnlyList<SearchResultItem>)Array.Empty<SearchResultItem>();
                        await Task.Delay(250, contentToken);
                        Interlocked.Exchange(ref _contentErrors, 0);
                        var roots = Volatile.Read(ref _contentIndexFolders);
                        var cachedResults = _contentIndexer.SearchCachedContent(contentKeyword, 25, roots, contentToken);
                        var priority = await SearchFilesAsync(orQueries, DocumentTextExtractor.SupportedExtensions.ToArray(), 100, contentToken);
                        var candidates = ContentCandidateEnumerator.Enumerate(roots,
                            priority.Select(r => r.FullPath).Concat(_customFolderProvider.GetIndexedFilePaths()), contentToken,
                            (_, _) => Interlocked.Increment(ref _contentErrors))
                            .Where(path => !_contentIndexer.HasCurrentEntry(path) ||
                                !roots.Any(root => BackgroundContentIndexer.IsPathWithinFolder(path, root)));
                        int remaining = Math.Max(0, 25 - cachedResults.Count);
                        var liveResults = remaining > 0
                            ? await _fullTextProvider.SearchContentAsync(candidates, contentKeyword, remaining, contentToken)
                            : Array.Empty<SearchResultItem>();
                        return (IReadOnlyList<SearchResultItem>)cachedResults.Concat(liveResults)
                            .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.First()).Take(25).ToList();
                    }, contentToken);

                    appTask = _appProvider.SearchAsync(singleQuery, 5, token);
                    settingsTask = _settingsProvider.SearchAsync(singleQuery, 5, token);
                    fileTask = SearchFilesAsync(orQueries, null, 30, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }
                else if (folderOnly)
                {
                    appTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    settingsTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    customFolderTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    fileTask = SearchFilesAsync(orQueries, allowedExtensions, 50, token);
                }
                else if (allowedExtensions != null)
                {
                    appTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    settingsTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    int limit = (orQueries.Count == 0) ? 100 : 50;
                    fileTask = SearchFilesAsync(orQueries, allowedExtensions, limit, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }
                else
                {
                    // Jika multi-OR, jalankan app & settings search dengan kata pertama saja jika ada
                    appTask = _appProvider.SearchAsync(singleQuery, 5, token);
                    settingsTask = _settingsProvider.SearchAsync(singleQuery, 5, token);
                    fileTask = SearchFilesAsync(orQueries, null, 30, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }

                async Task<IReadOnlyList<SearchResultItem>> CollectNameResultsAsync()
                {
                    await Task.WhenAll(appTask, settingsTask, fileTask, customFolderTask);
                    token.ThrowIfCancellationRequested();
                    var apps = await appTask;
                    var settings = await settingsTask;
                    var files = (await fileTask).Concat(await customFolderTask).ToList();
                    AppLogger.Log($"Search query='{rawQuery}', appResults={apps.Count}, settingsResults={settings.Count}, fileResults={files.Count}");
                    return apps.Concat(settings).Concat(files).ToList();
                }

                bool telemetryRecorded = false;
                void PublishResults(IReadOnlyList<SearchResultItem> candidates, bool contentPhaseComplete)
                {
                    if (token.IsCancellationRequested) return;
                    candidates = candidates.Where(r => ResultSourceFilter switch {
                        "Isi" => r.MatchCount > 0,
                        "Nama" => r.MatchCount == 0,
                        _ => true
                    }).ToArray();
                    var filteredFiles = candidates.Where(r => r.Type == SearchResultType.File || r.Type == SearchResultType.Folder);
                    if (folderOnly)
                    {
                        filteredFiles = filteredFiles.Where(r => r.Type == SearchResultType.Folder);
                    }
                    else if (allowedExtensions != null)
                    {
                        filteredFiles = filteredFiles.Where(r =>
                            r.Type == SearchResultType.File && allowedExtensions.Contains(Path.GetExtension(r.FullPath)));
                    }

                    var appSettings = Services.SettingsService.Current;
                    if (appSettings.ExtensionFilterMode != Services.ExtensionFilterMode.All)
                    {
                        var globalExts = appSettings.GetParsedExtensions();
                        if (globalExts.Count > 0)
                        {
                            if (appSettings.ExtensionFilterMode == Services.ExtensionFilterMode.IncludeOnly)
                            {
                                filteredFiles = filteredFiles.Where(r => r.Type != SearchResultType.File ||
                                    globalExts.Contains(Path.GetExtension(r.FullPath)));
                            }
                            else if (appSettings.ExtensionFilterMode == Services.ExtensionFilterMode.Exclude)
                            {
                                filteredFiles = filteredFiles.Where(r => r.Type != SearchResultType.File ||
                                    !globalExts.Contains(Path.GetExtension(r.FullPath)));
                            }
                        }
                    }

                    var sortedResults = candidates.Where(r => r.Type == SearchResultType.Application || r.Type == SearchResultType.WindowsSetting)
                        .Concat(filteredFiles)
                        .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.OrderByDescending(r => r.Score).First())
                        .OrderByDescending(r => r.Type == SearchResultType.Application || r.Type == SearchResultType.WindowsSetting ? 1 : 0)
                        .ThenByDescending(r => r.Score)
                        .Take(string.IsNullOrWhiteSpace(queryCleaned) && allowedExtensions != null ? 100 : 30)
                        .ToList();

                    bool searchComplete = !isContentSearch || contentPhaseComplete;
                    if (searchComplete)
                    {
                        sw.Stop();
                        if (!telemetryRecorded)
                        {
                            telemetryRecorded = true;
                            ImpactTelemetryTracker.Instance.RecordSearch(sw.ElapsedMilliseconds, isContentSearch, sortedResults.Count);
                        }
                    }
                    long elapsedMs = sw.ElapsedMilliseconds;

                    App.Current?.Dispatcher.Invoke(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        IsSearching = !searchComplete;
                        OnPropertyChanged(nameof(IsSearching));
                        var docExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".md" };
                        var sheetExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".xls", ".xlsx", ".xlsm", ".xlsb", ".csv" };
                        var filtered = sortedResults.Where(item => ActiveCategoryFilter switch
                        {
                            "Aplikasi" => item.Type == SearchResultType.Application,
                            "Pengaturan" => item.Type == SearchResultType.WindowsSetting,
                            "Folder" => item.Type == SearchResultType.Folder,
                            "File" => item.Type == SearchResultType.File,
                            "Dokumen" => item.Type == SearchResultType.File && docExts.Contains(Path.GetExtension(item.FullPath ?? "")),
                            "PDF" => item.Type == SearchResultType.File && Path.GetExtension(item.FullPath ?? "").Equals(".pdf", StringComparison.OrdinalIgnoreCase),
                            "Spreadsheet" => item.Type == SearchResultType.File && sheetExts.Contains(Path.GetExtension(item.FullPath ?? "")),
                            _ => true
                        }).ToList();

                        var previous = _lastPublishedQuery == rawQuery ? SelectedResult : null;
                        _lastPublishedQuery = rawQuery;
                        Results.Clear();
                        if (TryEvaluateMath(QueryText ?? string.Empty, out string calcResult))
                        {
                            Results.Add(new ResultItemViewModel(new SearchResultItem
                            {
                                Title = $"= {calcResult}",
                                FullPath = calcResult,
                                Subtitle = $"Kalkulator: {(QueryText ?? string.Empty).Trim()}",
                                Type = SearchResultType.File
                            }));
                        }
                        foreach (var item in filtered)
                        {
                            if (previous != null && item.FullPath.Equals(previous.FullPath, StringComparison.OrdinalIgnoreCase) &&
                                item.FileSize == previous.Item.FileSize && item.DateModified == previous.Item.DateModified)
                            { previous.UpdateSearchItem(item); Results.Add(previous); }
                            else Results.Add(new ResultItemViewModel(item));
                        }

                        var previousSelection = Results.FirstOrDefault(result =>
                            string.Equals(result.FullPath, SelectedResult?.FullPath, StringComparison.OrdinalIgnoreCase));
                        if (previousSelection == null && Results.Count > 0)
                            previousSelection = Results[0];
                        SelectedResult = previousSelection;

                        IndexStatsText = isContentSearch
                            ? $"Isi: {_contentIndexFolders.Count} folder • {_contentIndexer.CachedCount} dokumen • maks. 25 hasil • {(_contentIndexer.IsRunning ? "mengindeks" : "indeks siap")} • {_contentIndexer.Errors.Count + Volatile.Read(ref _contentErrors)} gagal"
                            : $"{sw.ElapsedMilliseconds} ms • {ImpactTelemetryTracker.Instance.GetCompactSummary()}";
                        if (Results.Count > 0)
                        {
                            string filterHint = folderOnly ? " [Hanya Folder]" : (filterDisplayLabel != null ? $" [{filterDisplayLabel}]" : "");
                            StatusText = $"Ditemukan {Results.Count} item{filterHint} ({sw.ElapsedMilliseconds} ms)";
                        }
                        else
                        {
                            SelectedResult = null;
                            string filterName = folderOnly ? "folder" : (filterDisplayLabel != null ? $"file {filterDisplayLabel}" : "hasil");
                            StatusText = $"Tidak ditemukan {filterName} untuk '{rawQuery}'";
                        }
                    });
                }

                await ProgressiveSearchPipeline.ExecuteAsync(
                    CollectNameResultsAsync(),
                    startContentSearch,
                    nameResults => PublishResults(nameResults, contentPhaseComplete: false),
                    (nameResults, contentResults) =>
                    {
                        var merged = nameResults.Concat(contentResults).ToList();
                        PublishResults(merged, contentPhaseComplete: true);
                    },
                    token,
                    publishEmptyContentResults: isContentSearch);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                AppLogger.Log("Search failed: " + ex.Message);
                App.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (!token.IsCancellationRequested) { IsSearching = false; OnPropertyChanged(nameof(IsSearching)); StatusText = "Pencarian gagal: " + ex.Message; }
                });
            }
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public void Dispose()
    {
        lock (_indexSchedulingLock) { _disposed = true; _incrementalTimer.Dispose(); }
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        lock (_contentIndexRefreshLock)
        {
            _contentIndexRefreshTimer?.Dispose();
            _contentIndexRefreshTimer = null;
        }
        _contentIndexer.Dispose();
        GC.SuppressFinalize(this);
    }

    private static bool TryEvaluateMath(string query, out string formattedResult)
    {
        formattedResult = string.Empty;
        if (string.IsNullOrWhiteSpace(query)) return false;

        string expr = query.Trim().Replace(',', '.');
        if (!System.Text.RegularExpressions.Regex.IsMatch(expr, @"^[0-9+\-*/%().\s]+$"))
            return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(expr, @"[+\-*/%]"))
            return false;

        try
        {
            var raw = new System.Data.DataTable().Compute(expr, null);
            if (raw == null || raw == DBNull.Value) return false;
            double val = Convert.ToDouble(raw, System.Globalization.CultureInfo.InvariantCulture);
            if (double.IsNaN(val) || double.IsInfinity(val)) return false;

            formattedResult = Math.Abs(val % 1) < 1e-10
                ? val.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)
                : val.ToString("G12", System.Globalization.CultureInfo.CurrentCulture);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
