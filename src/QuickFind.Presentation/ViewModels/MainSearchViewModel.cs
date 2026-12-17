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
    private CancellationTokenSource? _duplicateCts;

    public string ContentKeyword => SearchQueryParser.Parse(QueryText).ContentKeyword;

    private string? _activeScopeFolder;
    public string? ActiveScopeFolder
    {
        get => _activeScopeFolder;
        set
        {
            string? normalized = string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value);
            if (string.Equals(_activeScopeFolder, normalized, StringComparison.OrdinalIgnoreCase)) return;
            _activeScopeFolder = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveScopeFolder));
            OnPropertyChanged(nameof(ActiveScopeLabel));
            TriggerSearchDebounced();
        }
    }
    public bool HasActiveScopeFolder => !string.IsNullOrWhiteSpace(_activeScopeFolder);
    public string ActiveScopeLabel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_activeScopeFolder)) return string.Empty;
            string name = Path.GetFileName(_activeScopeFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? _activeScopeFolder : name;
        }
    }

    private IntPtr _targetFileDialogHandle;
    public IntPtr TargetFileDialogHandle
    {
        get => _targetFileDialogHandle;
        set
        {
            if (_targetFileDialogHandle == value) return;
            _targetFileDialogHandle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasTargetFileDialog));
        }
    }
    public bool HasTargetFileDialog => _targetFileDialogHandle != IntPtr.Zero;

    public ObservableCollection<DuplicateFileGroup> DuplicateGroups { get; } = new();
    private string _duplicateScanFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    public string DuplicateScanFolder
    {
        get => _duplicateScanFolder;
        set { if (_duplicateScanFolder == value) return; _duplicateScanFolder = value; OnPropertyChanged(); }
    }
    private string _duplicateStatusText = "Pilih folder lalu klik Pindai Duplikat.";
    public string DuplicateStatusText
    {
        get => _duplicateStatusText;
        set { if (_duplicateStatusText == value) return; _duplicateStatusText = value; OnPropertyChanged(); }
    }
    private bool _isScanningDuplicates;
    public bool IsScanningDuplicates
    {
        get => _isScanningDuplicates;
        private set { if (_isScanningDuplicates == value) return; _isScanningDuplicates = value; OnPropertyChanged(); }
    }

    public async Task ScanDuplicatesAsync(string? folder = null)
    {
        string target = string.IsNullOrWhiteSpace(folder) ? DuplicateScanFolder : folder;
        if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
        {
            DuplicateStatusText = "Folder tidak ditemukan.";
            return;
        }
        DuplicateScanFolder = target;
        _duplicateCts?.Cancel();
        _duplicateCts = new CancellationTokenSource();
        var token = _duplicateCts.Token;

        IsScanningDuplicates = true;
        DuplicateGroups.Clear();
        DuplicateStatusText = $"Memindai duplikat di {target}…";

        try
        {
            var progress = new Progress<string>(msg => DuplicateStatusText = msg);
            var groups = await DuplicateFinderService.FindDuplicatesAsync(new[] { target }, minSizeBytes: 1, progress, token);
            if (token.IsCancellationRequested) return;
            foreach (var g in groups) DuplicateGroups.Add(g);
            long totalWasted = groups.Sum(g => g.WastedBytes);
            DuplicateStatusText = groups.Count == 0
                ? "Tidak ditemukan file duplikat."
                : $"Ditemukan {groups.Count} grup duplikat (potensi hemat {DuplicateFileGroup.FormatBytes(totalWasted)}).";
        }
        catch (OperationCanceledException)
        {
            DuplicateStatusText = "Pemindaian duplikat dibatalkan.";
        }
        catch (Exception ex)
        {
            DuplicateStatusText = $"Gagal memindai duplikat: {ex.Message}";
        }
        finally
        {
            IsScanningDuplicates = false;
        }
    }

    public void CancelDuplicateScan() => _duplicateCts?.Cancel();

    public void ExportCurrentResults(string outputPath)
    {
        var items = Results.Select(r => r.Item).ToList();
        SearchResultExporter.Export(outputPath, items, QueryText ?? string.Empty);
        StatusText = $"Berhasil mengekspor {items.Count} hasil ke {Path.GetFileName(outputPath)}";
    }
    private readonly System.Threading.Timer _incrementalTimer;
    private int _contentErrors;
    private string _queryText = "";
    private string? _lastPublishedQuery;
    public bool IsSearching { get; private set; }
    private string _resultSourceFilter = NormalizeSourceFilter(Services.SettingsService.Current.DefaultSourceFilter);
    public string ResultSourceFilter
    {
        get => _resultSourceFilter;
        set
        {
            string normalized = NormalizeSourceFilter(value);
            if (_resultSourceFilter == normalized) return;
            _resultSourceFilter = normalized;
            if (normalized == "Isi" && !_isContentIndexingEnabled)
            {
                _isContentIndexingEnabled = true;
                OnPropertyChanged(nameof(IsContentIndexingEnabled));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasActiveSearchFilter));
            OnPropertyChanged(nameof(ActiveSearchFilterLabel));
            RefreshSearchResults();
        }
    }
    public bool HasActiveSearchFilter => _resultSourceFilter != "Semua" || _activeCategoryFilter != "Semua";
    public string ActiveSearchFilterLabel
    {
        get
        {
            var parts = new List<string>();
            if (_resultSourceFilter == "Nama") parts.Add("Nama file");
            else if (_resultSourceFilter == "Isi") parts.Add("Isi dokumen");
            if (_activeCategoryFilter != "Semua") parts.Add(_activeCategoryFilter);
            return string.Join(" • ", parts);
        }
    }
    private static string NormalizeSourceFilter(string? value) => value switch
    {
        "Nama" or "Isi" => value,
        _ => "Semua"
    };
    private static string NormalizeCategoryFilter(string? value) => value switch
    {
        "Dokumen" or "Folder" or "Aplikasi" or "File" => value,
        _ => "Semua"
    };
    public void ResetSearchFilters()
    {
        ResultSourceFilter = "Semua";
        ActiveCategoryFilter = "Semua";
        Services.SettingsService.Current.DefaultSourceFilter = "Semua";
        Services.SettingsService.Current.DefaultCategoryFilter = "Semua";
        Services.SettingsService.Save(Services.SettingsService.Current);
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
    public DocumentContent? TryLoadCachedDocument(string path) => _contentIndexer.TryLoadCurrentContent(path);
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

    private string _activeCategoryFilter = NormalizeCategoryFilter(Services.SettingsService.Current.DefaultCategoryFilter);
    public string ActiveCategoryFilter
    {
        get => _activeCategoryFilter;
        set
        {
            string normalized = NormalizeCategoryFilter(value);
            if (_activeCategoryFilter != normalized)
            {
                _activeCategoryFilter = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasActiveSearchFilter));
                OnPropertyChanged(nameof(ActiveSearchFilterLabel));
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
        }, null, contentIndexer == null ? TimeSpan.FromMinutes(15) : Timeout.InfiniteTimeSpan, TimeSpan.FromMinutes(15));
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
        ParsedSearchQuery parsed,
        int maxResults,
        CancellationToken cancellationToken)
    {
        // Saat filter noise aktif, ambil kandidat lebih banyak supaya baris cache/temp yang
        // nanti dibuang di PublishResults tidak menghabiskan jatah 30 hasil teratas.
        bool hideNoise = Services.SettingsService.Current.HideNoiseFiles
            && !NoiseFileFilter.QueryMentionsNoise(parsed.RawQuery);
        int fetchLimit = hideNoise ? Math.Max(maxResults * 4, 120) : maxResults;
        int candidateLimit = parsed.ScopePaths.Count > 0 || parsed.HasMetadataFilters
            ? Math.Max(fetchLimit * 5, 200)
            : fetchLimit;
        var nativeQueries = parsed.OrClauses.Count > 0 ? parsed.OrClauses : new[] { string.Empty };
        var nativeTask = _fileSearchProvider.SearchMultiAsync(nativeQueries, parsed.AllowedExtensions, candidateLimit, cancellationToken);
        var scopedDirectTask = parsed.ScopePaths.Count > 0
            ? EnumerateScopedMatchesAsync(parsed, candidateLimit, cancellationToken)
            : Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

        IReadOnlyList<SearchResultItem> everythingResults = Array.Empty<SearchResultItem>();
        if (_secondaryFileSearchProvider != null)
        {
            var everythingClauses = nativeQueries.Select(parsed.ToEverythingQuery).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var everythingTask = _secondaryFileSearchProvider.SearchMultiAsync(everythingClauses, parsed.AllowedExtensions, candidateLimit, cancellationToken);
            await Task.WhenAll(nativeTask, everythingTask, scopedDirectTask);
            everythingResults = everythingTask.Result;
        }
        else
        {
            await Task.WhenAll(nativeTask, scopedDirectTask);
        }

        return nativeTask.Result
            .Concat(everythingResults)
            .Concat(scopedDirectTask.Result)
            .Where(parsed.MatchesResult)
            .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(r => r.Score).First())
            .OrderByDescending(r => r.Score)
            .Take(fetchLimit)
            .ToList();
    }

    private static Task<IReadOnlyList<SearchResultItem>> EnumerateScopedMatchesAsync(
        ParsedSearchQuery parsed, int maxResults, CancellationToken cancellationToken) =>
        Task.Run<IReadOnlyList<SearchResultItem>>(() =>
        {
            var results = new List<SearchResultItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (string scope in parsed.ScopePaths)
            {
                if (!Directory.Exists(scope)) continue;
                int visited = 0;
                foreach (string entryPath in Directory.EnumerateFileSystemEntries(scope, "*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++visited > 5000 || results.Count >= maxResults) break;
                    if (!seen.Add(entryPath)) continue;

                    bool isDir = Directory.Exists(entryPath);
                    if (parsed.FolderOnly && !isDir) continue;
                    string name = Path.GetFileName(entryPath);
                    if (parsed.OrClauses.Count > 0 &&
                        !parsed.OrClauses.Any(clause =>
                            clause.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                  .All(tok => name.Contains(tok, StringComparison.OrdinalIgnoreCase) ||
                                              entryPath.Contains(tok, StringComparison.OrdinalIgnoreCase))))
                    {
                        continue;
                    }

                    ulong size = 0;
                    DateTime modified = DateTime.MinValue;
                    try
                    {
                        if (isDir) modified = Directory.GetLastWriteTime(entryPath);
                        else { var fi = new FileInfo(entryPath); size = (ulong)fi.Length; modified = fi.LastWriteTime; }
                    }
                    catch { }

                    var item = new SearchResultItem
                    {
                        Title = name,
                        Subtitle = entryPath,
                        FullPath = entryPath,
                        Type = isDir ? SearchResultType.Folder : SearchResultType.File,
                        FileSize = size,
                        DateModified = modified == DateTime.MinValue ? null : modified,
                        Score = 550
                    };
                    if (parsed.MatchesResult(item)) results.Add(item);
                }
            }
            return results;
        }, cancellationToken);

    private bool _isContentIndexingEnabled = Services.SettingsService.Current.ContentSearchEnabled
        || NormalizeSourceFilter(Services.SettingsService.Current.DefaultSourceFilter) == "Isi";
    public bool IsContentIndexingEnabled
    {
        get => _isContentIndexingEnabled;
        set
        {
            if (!value && ResultSourceFilter == "Isi") ResultSourceFilter = "Semua";
            if (_isContentIndexingEnabled != value)
            {
                _isContentIndexingEnabled = value;
                Services.SettingsService.Current.ContentSearchEnabled = value;
                Services.SettingsService.Save(Services.SettingsService.Current);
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
                var parsedQuery = SearchQueryParser.Parse(rawQuery);
                if (!string.IsNullOrWhiteSpace(_activeScopeFolder) &&
                    !parsedQuery.ScopePaths.Contains(_activeScopeFolder, StringComparer.OrdinalIgnoreCase))
                {
                    var scopes = parsedQuery.ScopePaths.Concat(new[] { _activeScopeFolder }).ToArray();
                    parsedQuery = new ParsedSearchQuery
                    {
                        RawQuery = parsedQuery.RawQuery,
                        OrClauses = parsedQuery.OrClauses,
                        ContentKeyword = parsedQuery.ContentKeyword,
                        AllowedExtensions = parsedQuery.AllowedExtensions,
                        FilterDisplayLabel = parsedQuery.FilterDisplayLabel,
                        FolderOnly = parsedQuery.FolderOnly,
                        ExcludeTerms = parsedQuery.ExcludeTerms,
                        ScopePaths = scopes,
                        MinSizeBytes = parsedQuery.MinSizeBytes,
                        MaxSizeBytes = parsedQuery.MaxSizeBytes,
                        ModifiedAfter = parsedQuery.ModifiedAfter,
                        ModifiedBefore = parsedQuery.ModifiedBefore,
                        RegexPattern = parsedQuery.RegexPattern,
                        CompiledRegex = parsedQuery.CompiledRegex
                    };
                }

                string contentKeyword = isContentSearch ? parsedQuery.ContentKeyword : "";
                bool folderOnly = !isContentSearch && parsedQuery.FolderOnly;
                var allowedExtensions = parsedQuery.AllowedExtensions;
                string? filterDisplayLabel = parsedQuery.FilterDisplayLabel;
                var orQueries = parsedQuery.OrClauses;
                string singleQuery = parsedQuery.PrimaryClause;
                string queryCleaned = string.Join(" ", orQueries);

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
                        var contentParsed = ContentQueryEvaluator.Parse(contentKeyword);
                        if (!contentParsed.HasMinimumLength)
                            return (IReadOnlyList<SearchResultItem>)Array.Empty<SearchResultItem>();
                        await Task.Delay(250, contentToken);
                        Interlocked.Exchange(ref _contentErrors, 0);
                        // Batas aman: pencarian isi live tidak boleh menyusuri seluruh drive.
                        // Sisanya ditangani indeks latar belakang yang sudah berjalan.
                        const int MaxLiveCandidates = 600;

                        var configuredRoots = Volatile.Read(ref _contentIndexFolders);
                        var searchRoots = parsedQuery.ScopePaths.Count > 0
                            ? parsedQuery.ScopePaths.Where(Directory.Exists).ToArray()
                            : configuredRoots;

                        var cachedResults = _contentIndexer.SearchCachedContent(contentKeyword, 25, searchRoots, contentToken)
                            .Where(parsedQuery.MatchesResult)
                            .ToList();

                        var priority = await SearchFilesAsync(parsedQuery, 100, contentToken);
                        var candidates = ContentCandidateEnumerator.Enumerate(searchRoots,
                            priority.Select(r => r.FullPath).Concat(_customFolderProvider.GetIndexedFilePaths()), contentToken,
                            (_, _) => Interlocked.Increment(ref _contentErrors))
                            .Where(path =>
                                (parsedQuery.AllowedExtensions == null || parsedQuery.AllowedExtensions.Contains(Path.GetExtension(path))) &&
                                (parsedQuery.ScopePaths.Count == 0 || parsedQuery.ScopePaths.Any(s => BackgroundContentIndexer.IsPathWithinFolder(path, s))) &&
                                (!_contentIndexer.HasCurrentEntry(path) ||
                                 !configuredRoots.Any(root => BackgroundContentIndexer.IsPathWithinFolder(path, root))))
                            .Take(MaxLiveCandidates);

                        int remaining = Math.Max(0, 25 - cachedResults.Count);
                        var liveResults = remaining > 0
                            ? (await _fullTextProvider.SearchContentAsync(candidates, contentKeyword, remaining * 2, contentToken))
                                .Where(parsedQuery.MatchesResult)
                                .Take(remaining)
                                .ToList()
                            : new List<SearchResultItem>();

                        return (IReadOnlyList<SearchResultItem>)cachedResults.Concat(liveResults)
                            .GroupBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.OrderByDescending(x => x.Score).First())
                            .OrderByDescending(r => r.Score)
                            .Take(25)
                            .ToList();
                    }, contentToken);

                    bool skipApps = parsedQuery.HasMetadataFilters || allowedExtensions != null;
                    appTask = skipApps ? Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>()) : _appProvider.SearchAsync(singleQuery, 5, token);
                    settingsTask = skipApps ? Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>()) : _settingsProvider.SearchAsync(singleQuery, 5, token);
                    fileTask = SearchFilesAsync(parsedQuery, 30, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }
                else if (folderOnly)
                {
                    appTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    settingsTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    customFolderTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    fileTask = SearchFilesAsync(parsedQuery, 50, token);
                }
                else if (allowedExtensions != null || parsedQuery.HasMetadataFilters)
                {
                    appTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    settingsTask = Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
                    int limit = (orQueries.Count == 0) ? 100 : 50;
                    fileTask = SearchFilesAsync(parsedQuery, limit, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }
                else
                {
                    appTask = _appProvider.SearchAsync(singleQuery, 5, token);
                    settingsTask = _settingsProvider.SearchAsync(singleQuery, 5, token);
                    fileTask = SearchFilesAsync(parsedQuery, 30, token);
                    customFolderTask = _customFolderProvider.SearchAsync(singleQuery, 20, token);
                }

                async Task<IReadOnlyList<SearchResultItem>> CollectNameResultsAsync()
                {
                    await Task.WhenAll(appTask, settingsTask, fileTask, customFolderTask);
                    token.ThrowIfCancellationRequested();
                    var apps = await appTask;
                    var settings = await settingsTask;
                    var files = (await fileTask).Concat(await customFolderTask).Where(parsedQuery.MatchesResult).ToList();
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
                    var filteredFiles = candidates
                        .Where(r => r.Type == SearchResultType.File || r.Type == SearchResultType.Folder)
                        .Where(parsedQuery.MatchesResult);

                    var appSettings = Services.SettingsService.Current;
                    int noiseHidden = 0;
                    if (appSettings.HideNoiseFiles && !NoiseFileFilter.QueryMentionsNoise(rawQuery))
                    {
                        var keptFiles = new List<SearchResultItem>();
                        foreach (var row in filteredFiles)
                        {
                            if (NoiseFileFilter.IsNoise(row.FullPath, row.Type == SearchResultType.Folder))
                                noiseHidden++;
                            else
                                keptFiles.Add(row);
                        }
                        filteredFiles = keptFiles;
                    }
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
                        .Take(string.IsNullOrWhiteSpace(queryCleaned) && (allowedExtensions != null || parsedQuery.HasMetadataFilters || HasActiveScopeFolder) ? 100 : 30)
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
                            string noiseHint = noiseHidden > 0 ? $" • {noiseHidden} noise disembunyikan" : "";
                            StatusText = $"Ditemukan {Results.Count} item{filterHint}{noiseHint} ({sw.ElapsedMilliseconds} ms)";
                        }
                        else
                        {
                            SelectedResult = null;
                            string filterName = folderOnly ? "folder" : (filterDisplayLabel != null ? $"file {filterDisplayLabel}" : "hasil");
                            string noiseHint = noiseHidden > 0 ? $" ({noiseHidden} file cache/temp disembunyikan)" : "";
                            StatusText = $"Tidak ditemukan {filterName} untuk '{rawQuery}'{noiseHint}";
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
        _duplicateCts?.Cancel();
        _duplicateCts?.Dispose();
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
