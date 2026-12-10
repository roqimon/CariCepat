using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using QuickFind.Presentation.ViewModels;
using QuickFind.WindowsIntegration.Hotkeys;
using QuickFind.WindowsIntegration.Shell;
using Clipboard = System.Windows.Clipboard;
using Point = System.Windows.Point;
using DataObject = System.Windows.DataObject;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;

namespace QuickFind.Presentation;

public partial class MainWindow : Window
{
    private MainSearchViewModel? ViewModel => DataContext as MainSearchViewModel;
    private readonly GlobalHotkeyManager _hotkeyManager = new();
    public bool IsGlobalHotkeyRegistered { get; private set; }

    private void SearchPill_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // A click inside the TextBox must remain unhandled so WPF can place the caret
        // and preserve normal selection, deletion, and replacement behavior.
        if (e.OriginalSource is DependencyObject source &&
            FindVisualParent<System.Windows.Controls.TextBox>(source) == SearchInputBox)
        {
            return;
        }

        SearchInputBox?.Focus();
        if (SearchInputBox != null)
        {
            SearchInputBox.CaretIndex = SearchInputBox.Text.Length;
        }
        e.Handled = true;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll")]
    private static extern bool LockSetForegroundWindow(uint uLockCode);

    private const uint LSFW_UNLOCK = 2;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private PreviewHandlerControl? _previewControl;
    private readonly Dictionary<int, System.Windows.Documents.Run> _finderMatches = new();
    private int _finderCurrentIndex = -1;
    private bool _pdfTextFinderMode = true;
    private LowLevelKeyboardHook? _keyboardHook;

    public void SetKeyboardHook(LowLevelKeyboardHook hook)
    {
        _keyboardHook = hook;
    }

    private bool _hasPendingTextSelection = false;

    public void AppendBufferedCharacter(char c)
    {
        // Karakter pertama yang diketik saat jendela baru muncul
        if (_hasPendingTextSelection)
        {
            _hasPendingTextSelection = false;
            if (ViewModel != null)
            {
                ViewModel.QueryText = c.ToString();
            }
            else
            {
                SearchInputBox.Text = c.ToString();
            }
            SearchInputBox.CaretIndex = SearchInputBox.Text.Length;
            return;
        }

        if (ViewModel != null)
        {
            ViewModel.QueryText += c;
        }
        else
        {
            SearchInputBox.Text += c;
        }
        SearchInputBox.CaretIndex = SearchInputBox.Text.Length;
    }

    public MainWindow()
    {
        InitializeComponent();
        ApplyCurrentTheme();
        _indexUiTimer.Tick += (_, _) => { ViewModel?.RefreshIndexPresentation(); UpdateEmptyState(); };
        SourceInitialized += (s, e) => EnableAcrylicBlur();
        var s = Services.SettingsService.Current;
        if (s.WindowWidth >= MinWidth) Width = s.WindowWidth;
        if (s.WindowHeight >= MinHeight) Height = s.WindowHeight;
        SizeChanged += (sender, args) =>
        {
            if (IsLoaded && IsVisible && args.NewSize.Width >= MinWidth && args.NewSize.Height >= MinHeight)
            {
                Services.SettingsService.Current.WindowWidth = args.NewSize.Width;
                Services.SettingsService.Current.WindowHeight = args.NewSize.Height;
                Services.SettingsService.Save(Services.SettingsService.Current);
            }
        };
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;
        _previewControl = new PreviewHandlerControl();
        NativePreviewHost.Child = _previewControl;

        Loaded += (s, e) =>
        {
            _indexUiTimer.Start();
            ApplyCurrentTheme();
            FocusSearchBar();
            ApplyPreviewZoom(Services.SettingsService.Current.PreviewZoom, save: false);
            UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
            {
                InvalidateVisual();
                UpdateLayout();
            });

            // Register the configured shortcut; do not silently keep Alt+Space/Ctrl+Space.
            var hotkey = Services.SettingsService.Current.GetHotkeyTuple();
            IsGlobalHotkeyRegistered = _hotkeyManager.Register(this, hotkey.vkCode, hotkey.alt, hotkey.ctrl, hotkey.shift, hotkey.win, () =>
            {
                Dispatcher.Invoke(() =>
                {
                    ToggleVisibility();
                });
            });

            if (ViewModel != null)
            {
                ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            }
        };
        Closing += (s, e) =>
        {
            _previewControl?.Dispose();
            _previewControl = null;
            _indexUiTimer.Stop();
            _hotkeyManager.Dispose();
        };
    }

    private System.Threading.CancellationTokenSource? _previewDebounceCts;

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainSearchViewModel.ResultSourceFilter)) UpdateSourceFilterVisuals();
        if (e.PropertyName == nameof(MainSearchViewModel.IsPreviewVisible))
        {
            UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        }
        else if (e.PropertyName == nameof(MainSearchViewModel.SelectedResult))
        {
            _previewDebounceCts?.Cancel();
            _previewDebounceCts = new System.Threading.CancellationTokenSource();
            var token = _previewDebounceCts.Token;

            // Debounce 120ms saat navigasi cepat Up/Down agar tidak stutter
            Task.Delay(120, token).ContinueWith(t =>
            {
                if (t.IsCanceled || token.IsCancellationRequested) return;
                Dispatcher.Invoke(() =>
                {
                    UpdateNativePreview();
                });
            }, TaskScheduler.Default);
        }
    }

    private bool _auxiliaryDialogOpen;
    private readonly DispatcherTimer _indexUiTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void UpdateWindowWidth(bool isPreviewVisible)
    {
        var area = SystemParameters.WorkArea;
        MinWidth = isPreviewVisible ? Math.Min(900, area.Width - 32) : 460;
        MinHeight = isPreviewVisible ? 480 : 320;
        Width = isPreviewVisible ? Math.Min(1280, area.Width - 48) : 520;
        Height = isPreviewVisible ? Math.Min(760, area.Height - 48) : 420;
        // Keep one discoverable HWND across modes; toggling this property recreates it
        // and can turn a compact-mode transition into an unintended deactivation/hide.
        ShowInTaskbar = true;
        Topmost = !isPreviewVisible;
        ResultsColumn.Width = isPreviewVisible ? new GridLength(280) : new GridLength(1, GridUnitType.Star);
        ResultsColumn.MinWidth = isPreviewVisible ? 220 : 0;
        PreviewColumn.Width = isPreviewVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PaneSplitter.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        ExpandedSidebar.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        PreviewPane.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        MaximizeButton.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        ModeLabel.Text = isPreviewVisible ? " / Pencarian" : "";
        KeyboardHints.Text = isPreviewVisible
            ? "↑ ↓  Navigasi     Enter  Buka     Ctrl+Enter  Lokasi     Esc  Tutup"
            : "↑ ↓  Navigasi     Enter  Buka     Ctrl+P  Lengkap";
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        if (!isPreviewVisible) ShowSearchWorkspace();
    }

    private void ShowSearchWorkspace()
    {
        SearchWorkspace.Visibility = Visibility.Visible;
        IndexWorkspace.Visibility = Visibility.Collapsed;
        NavSearch.SetResourceReference(BackgroundProperty, "ItemSelectedBackground");
        NavIndex.Background = System.Windows.Media.Brushes.Transparent;
    }

    private void NavSearch_Click(object sender, RoutedEventArgs e) { ShowSearchWorkspace(); FocusSearchBar(); }
    private void NavIndex_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        ViewModel.IsPreviewVisible = true;
        SearchWorkspace.Visibility = Visibility.Collapsed;
        IndexWorkspace.Visibility = Visibility.Visible;
        NavSearch.Background = System.Windows.Media.Brushes.Transparent;
        NavIndex.SetResourceReference(BackgroundProperty, "ItemSelectedBackground");
        ModeLabel.Text = " / Indeks";
        ViewModel.RefreshIndexPresentation();
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        _auxiliaryDialogOpen = true;
        try { new SettingsWindow { Owner = this }.ShowDialog(); }
        finally { _auxiliaryDialogOpen = false; ApplyCurrentTheme(); }
    }
    private void PreviewOpen_Click(object sender, RoutedEventArgs e) => OpenSelectedItem();
    private void PreviewFolder_Click(object sender, RoutedEventArgs e) => ShellLauncher.OpenParentFolder(ViewModel?.SelectedResult?.FullPath ?? "");
    private void StartIndex_Click(object sender, RoutedEventArgs e) => ViewModel?.StartContentIndex();
    private void StopIndex_Click(object sender, RoutedEventArgs e) => ViewModel?.PauseContentIndex();
    private void AddIndexFolder_Click(object sender, RoutedEventArgs e)
    {
        _auxiliaryDialogOpen = true;
        try
        {
            using var picker = new System.Windows.Forms.FolderBrowserDialog { Description = "Pilih folder untuk pencarian dan indeks dokumen", UseDescriptionForTitle = true };
            if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                ViewModel?.AddContentFolder(picker.SelectedPath);
        }
        finally { _auxiliaryDialogOpen = false; }
    }
    private void RemoveIndexFolder_Click(object sender, RoutedEventArgs e)
    {
        if (IndexFolderList.SelectedItem is string path) ViewModel?.RemoveContentFolder(path);
    }
    private void SourceFilter_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || sender is not System.Windows.Controls.Button button) return;
        ViewModel.ResultSourceFilter = button.Tag?.ToString() ?? "Semua";
        if (ViewModel.ResultSourceFilter == "Isi") ViewModel.IsContentIndexingEnabled = true;
        UpdateSourceFilterVisuals();
    }
    private void UpdateSourceFilterVisuals()
    {
        foreach (var chip in new[] { SourceAllButton, SourceNameButton, SourceContentButton })
            if (chip.Tag?.ToString() == ViewModel?.ResultSourceFilter) chip.SetResourceReference(BackgroundProperty, "ItemSelectedBackground");
            else chip.Background = System.Windows.Media.Brushes.Transparent;
    }
    private void UpdateEmptyState()
    {
        if (ViewModel == null) return;
        EmptyStatePanel.Visibility = ViewModel.Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool emptyQuery = string.IsNullOrWhiteSpace(ViewModel.QueryText);
        EmptyStateTitle.Text = emptyQuery ? "Temukan yang Anda butuhkan" : ViewModel.IsSearching ? "Mencari dokumen…" : "Tidak ada hasil";
        EmptyStateDescription.Text = emptyQuery ? "Ketik nama file, folder, atau isi dokumen."
            : ViewModel.IsSearching ? "Hasil nama file muncul lebih dahulu, disusul isi dokumen."
            : "Coba kata lain atau periksa folder pencarian di menu Indeks.";
    }
    private void ThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        bool dark = Services.SettingsService.Current.Theme == "Dark" ||
            (Services.SettingsService.Current.Theme == "System" && ThemeManager.IsSystemInDarkMode());
        Services.SettingsService.Current.Theme = dark ? "Light" : "Dark";
        Services.SettingsService.Save(Services.SettingsService.Current);
        ApplyCurrentTheme();
    }

    private void UpdateNativePreview()
    {
        var selected = ViewModel?.SelectedResult;
        _documentLoadCts?.Cancel();
        if (selected == null || string.IsNullOrWhiteSpace(selected.FullPath) || (!File.Exists(selected.FullPath) && !Directory.Exists(selected.FullPath)) || !(ViewModel?.IsPreviewVisible ?? false))
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            PdfWebView.Visibility = Visibility.Collapsed;
            FinderBar.Visibility = Visibility.Collapsed;
            TogglePdfModeButton.Visibility = Visibility.Collapsed;
            return;
        }

        // Muat fallback preview data hanya untuk item yang sedang aktif dipilih

        string ext = Path.GetExtension(selected.FullPath).ToLowerInvariant();
        bool isDocumentWithFinder = QuickFind.SearchProviders.Documents.DocumentTextExtractor.SupportedExtensions.Contains(ext);
        if (isDocumentWithFinder && (ViewModel?.IsContentIndexingEnabled ?? false) && _pdfTextFinderMode)
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            PdfWebView.Visibility = Visibility.Collapsed;
            TogglePdfModeButton.Visibility = Visibility.Visible;
            TogglePdfModeButton.Content = "Tampilan Asli";
            TextPreviewScrollViewer.Visibility = Visibility.Visible;
            _ = LoadDocumentTextForFinderAsync(selected.FullPath, ext);
            return;
        }

        if (ext is ".pdf")
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            TogglePdfModeButton.Visibility = (ViewModel?.IsContentIndexingEnabled ?? false) ? Visibility.Visible : Visibility.Collapsed;
            TogglePdfModeButton.Content = "Mode Finder";
            FinderBar.Visibility = (ViewModel?.IsContentIndexingEnabled ?? false) ? Visibility.Visible : Visibility.Collapsed;
            TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
            PdfWebView.Visibility = Visibility.Visible;
            _ = LoadPdfInWebViewAsync(selected.FullPath);
            return;
        }

        TogglePdfModeButton.Visibility = (isDocumentWithFinder && (ViewModel?.IsContentIndexingEnabled ?? false)) ? Visibility.Visible : Visibility.Collapsed;
        TogglePdfModeButton.Content = "Mode Finder";

        if (ext is ".pptx" or ".ppt" or ".docx" or ".doc" or ".xlsx" or ".xlsm")
        {
            PdfWebView.Visibility = Visibility.Collapsed;
            if (_previewControl != null && _previewControl.LoadFile(selected.FullPath))
            {
                NativePreviewHost.Visibility = Visibility.Visible;
                return;
            }
        }

        // Fallback jika bukan PDF / Presentation
        _previewControl?.UnloadPreview();
        NativePreviewHost.Visibility = Visibility.Collapsed;
        PdfWebView.Visibility = Visibility.Collapsed;
        _ = UpdatePreviewContentAsync(selected);
    }

    private async System.Threading.Tasks.Task UpdatePreviewContentAsync(QuickFind.Presentation.ViewModels.ResultItemViewModel selected)
    {
        await selected.EnsurePreviewLoadedAsync();
        if (ViewModel?.SelectedResult != selected) return;
        string ext = Path.GetExtension(selected.FullPath).ToLowerInvariant();
        if (QuickFind.SearchProviders.Documents.DocumentTextExtractor.SupportedExtensions.Contains(ext) &&
            (ViewModel?.IsContentIndexingEnabled ?? false) && _pdfTextFinderMode) return;

        string textToRender = selected.PreviewTextContent ?? string.Empty;
        string? q = ViewModel?.QueryText?.Trim();
        if (!string.IsNullOrEmpty(q) &&
            !textToRender.Contains(q, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(selected.FullPath) &&
            ext is ".txt" or ".md" or ".csv" or ".log" or ".json" or ".xml" or ".ini" or ".yaml" or ".yml")
        {
            try
            {
                var info = new FileInfo(selected.FullPath);
                if (info.Length <= 2 * 1024 * 1024)
                {
                    textToRender = await File.ReadAllTextAsync(selected.FullPath);
                }
            }
            catch { }
        }

        if (ViewModel?.SelectedResult != selected ||
            (QuickFind.SearchProviders.Documents.DocumentTextExtractor.SupportedExtensions.Contains(ext) &&
             (ViewModel?.IsContentIndexingEnabled ?? false) && _pdfTextFinderMode)) return;
        TextPreviewScrollViewer.Visibility = Visibility.Visible;
        RenderHighlightedPreview(textToRender, ViewModel?.ContentKeyword);
    }

    private QuickFind.ApplicationCore.Models.DocumentContent? _finderDocument;
    private string? _finderFilePath;
    private DateTime _finderStamp;
    private long _finderSize;
    private IReadOnlyList<QuickFind.ApplicationCore.Models.DocumentMatch> _finderLocations = Array.Empty<QuickFind.ApplicationCore.Models.DocumentMatch>();
    private CancellationTokenSource? _documentLoadCts;

    private readonly SemaphoreSlim _previewLoadGate = new(1, 1);
    private int _renderedFinderSection = -1;
    private int _renderedFinderStart;
    private int _renderedFinderEnd;

    private async Task LoadDocumentTextForFinderAsync(string filePath, string ext)
    {
        _documentLoadCts?.Cancel();
        _documentLoadCts?.Dispose();
        _documentLoadCts = new CancellationTokenSource();
        var token = _documentLoadCts.Token;
        try
        {
            var before = new FileInfo(filePath);
            DateTime stamp = before.LastWriteTimeUtc; long size = before.Length;
            var cached = _finderFilePath == filePath && _finderStamp == stamp && _finderSize == size ? _finderDocument : null;
            string keyword = ViewModel?.ContentKeyword ?? "";
            FinderMatchCountText.Text = "Memuat…";
            FinderPrevButton.IsEnabled = FinderNextButton.IsEnabled = false;
            var loaded = await Task.Run(async () =>
            {
                await _previewLoadGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    // Text Finder does not draw PDF glyph overlays. Retaining every glyph of every
                    // manual here wasted memory; exact source offsets/page references are sufficient.
                    var document = cached ?? QuickFind.SearchProviders.Documents.DocumentTextExtractor.Extract(filePath, token);
                    var matches = new QuickFind.ApplicationCore.Services.DocumentMatchNavigator(document, keyword, token);
                    return (document, matches);
                }
                finally { _previewLoadGate.Release(); }
            }, token);
            before.Refresh();
            if (before.LastWriteTimeUtc != stamp || before.Length != size) throw new IOException("Dokumen berubah saat diekstrak; pilih ulang untuk mencoba lagi.");
            if (!token.IsCancellationRequested && ViewModel?.SelectedResult?.FullPath == filePath && _pdfTextFinderMode)
            {
                _finderFilePath = filePath; _finderStamp = stamp; _finderSize = size;
                RenderDocumentWithMatches(loaded.document, keyword, loaded.matches);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ViewModel?.SelectedResult?.FullPath == filePath)
                RenderHighlightedPreview($"Gagal mengekstrak dokumen: {ex.Message}", null);
        }
    }

    private void RenderHighlightedPreview(string text, string? query)
    {
        _finderFilePath = null;
        RenderDocument(new QuickFind.ApplicationCore.Models.DocumentContent {
            Sections = new() { new() { Text = text } }
        }, query);
    }

    private void RenderDocument(QuickFind.ApplicationCore.Models.DocumentContent document, string? query) =>
        RenderDocumentWithMatches(document, query,
            new QuickFind.ApplicationCore.Services.DocumentMatchNavigator(document, query ?? ""));

    private void RenderDocumentWithMatches(QuickFind.ApplicationCore.Models.DocumentContent document, string? query,
        QuickFind.ApplicationCore.Services.DocumentMatchNavigator matches)
    {
        _finderDocument = document;
        _finderLocations = matches;
        _finderMatches.Clear();

        _finderCurrentIndex = matches.Count > 0 ? 0 : -1;
        _renderedFinderSection = -1;
        FinderBar.Visibility = !string.IsNullOrWhiteSpace(query) || TogglePdfModeButton.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        FinderPrevButton.IsEnabled = FinderNextButton.IsEnabled = matches.Count > 0;
        FinderMatchCountText.Text = $"0 / {matches.Count}";
        if (matches.Count > 0) HighlightAndScrollToCurrentMatch();
        else RenderFinderSection(0, -1);
    }

    private void RenderFinderSection(int sectionIndex, int matchIndex)
    {
        PreviewTextBlock.Inlines.Clear();
        _finderMatches.Clear();
        if (_finderDocument == null || _finderDocument.Sections.Count == 0) return;
        sectionIndex = Math.Clamp(sectionIndex, 0, _finderDocument.Sections.Count - 1);
        var section = _finderDocument.Sections[sectionIndex];
        int anchor = matchIndex >= 0 ? _finderLocations[matchIndex].Start : 0;
        int budget = _finderLocations.Count > 5000 ? 2000 : 12000;
        int start = section.Text.Length > budget ? Math.Max(0, anchor - budget / 3) : 0;
        int end = Math.Min(section.Text.Length, start + budget);
        if (matchIndex >= 0) end = Math.Max(end, anchor + _finderLocations[matchIndex].Length);
        _renderedFinderSection = sectionIndex; _renderedFinderStart = start; _renderedFinderEnd = end;
        if (section.Location.Length > 0)
            PreviewTextBlock.Inlines.Add(new System.Windows.Documents.Run($"{section.Location}\n\n") { FontWeight = FontWeights.SemiBold });
        if (start > 0) PreviewTextBlock.Inlines.Add(new System.Windows.Documents.Run("…\n"));
        int position = start;
        var visible = ((QuickFind.ApplicationCore.Services.DocumentMatchNavigator)_finderLocations).InWindow(sectionIndex, start, end);
        foreach (var hit in visible)
        {
            int i = hit.Ordinal;
            var match = hit.Match;
            if (match.Start < position)
            {
                var alias = _finderMatches.Values.LastOrDefault();
                if (alias != null) _finderMatches[i] = alias;
                continue;
            }
            if (match.Start > position) PreviewTextBlock.Inlines.Add(new System.Windows.Documents.Run(section.Text[position..match.Start]));
            var run = new System.Windows.Documents.Run(section.Text.Substring(match.Start, match.Length)) {
                Background = System.Windows.Media.Brushes.Gold, Foreground = System.Windows.Media.Brushes.Black, FontWeight = FontWeights.Bold
            };
            PreviewTextBlock.Inlines.Add(run); _finderMatches[i] = run;
            position = match.Start + match.Length;
        }
        if (position < end) PreviewTextBlock.Inlines.Add(new System.Windows.Documents.Run(section.Text[position..end]));
        if (end < section.Text.Length) PreviewTextBlock.Inlines.Add(new System.Windows.Documents.Run("\n… (cuplikan; gunakan tampilan asli untuk dokumen penuh)"));
        PagePositionText.Text = section.PageNumber is int page
            ? $"Hal. {page} / {_finderDocument.Sections.Count}" : $"Bagian {sectionIndex + 1} / {_finderDocument.Sections.Count}";
        PreviewPreviousPageButton.IsEnabled = sectionIndex > 0;
        PreviewNextPageButton.IsEnabled = sectionIndex + 1 < _finderDocument.Sections.Count;
        TextPreviewScrollViewer.ScrollToTop();
    }

    private void PreviewPreviousPage_Click(object sender, RoutedEventArgs e) => MovePreviewPage(-1);
    private void PreviewNextPage_Click(object sender, RoutedEventArgs e) => MovePreviewPage(1);
    private void MovePreviewPage(int delta)
    {
        if (_finderDocument == null || _finderDocument.Sections.Count == 0) return;
        RenderFinderSection(Math.Clamp(_renderedFinderSection + delta, 0, _finderDocument.Sections.Count - 1), -1);
        FinderMatchCountText.Text = $"{_finderLocations.Count} kecocokan";
    }

    private void HighlightAndScrollToCurrentMatch()
    {
        if (_finderCurrentIndex < 0 || _finderCurrentIndex >= _finderLocations.Count) return;
        var match = _finderLocations[_finderCurrentIndex];
        if (_renderedFinderSection != match.SectionIndex || match.Start < _renderedFinderStart || match.Start + match.Length > _renderedFinderEnd)
            RenderFinderSection(match.SectionIndex, _finderCurrentIndex);
        foreach (var run in _finderMatches.Values.Distinct()) run.Background = System.Windows.Media.Brushes.Gold;
        if (_finderMatches.TryGetValue(_finderCurrentIndex, out var active)) active.Background = System.Windows.Media.Brushes.DarkOrange;
        FinderMatchCountText.Text = $"{_finderCurrentIndex + 1} / {_finderLocations.Count} • {match.Location}";
        if (!_pdfTextFinderMode && ViewModel?.SelectedResult is { } selected && Path.GetExtension(selected.FullPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        { _ = LoadPdfInWebViewAsync(selected.FullPath); return; }
        if (!_finderMatches.TryGetValue(_finderCurrentIndex, out var activeRun)) return;
        TextPreviewScrollViewer.UpdateLayout();
        var rect = activeRun.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
        if (!rect.IsEmpty) TextPreviewScrollViewer.ScrollToVerticalOffset(Math.Max(0, rect.Top - TextPreviewScrollViewer.ViewportHeight * 0.35));
    }

    private void FinderPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_finderLocations.Count == 0) return;
        _finderCurrentIndex = (_finderCurrentIndex - 1 + _finderLocations.Count) % _finderLocations.Count;
        HighlightAndScrollToCurrentMatch();
    }

    private void FinderNext_Click(object sender, RoutedEventArgs e)
    {
        if (_finderLocations.Count == 0) return;
        _finderCurrentIndex = (_finderCurrentIndex + 1) % _finderLocations.Count;
        HighlightAndScrollToCurrentMatch();
    }

    private void TogglePdfMode_Click(object sender, RoutedEventArgs e)
    {
        _pdfTextFinderMode = !_pdfTextFinderMode;
        UpdateNativePreview();
    }

    private async System.Threading.Tasks.Task LoadPdfInWebViewAsync(string filePath)
    {
        try
        {
            await PdfWebView.EnsureCoreWebView2Async();
            PdfWebView.CoreWebView2.Settings.HiddenPdfToolbarItems =
                Microsoft.Web.WebView2.Core.CoreWebView2PdfToolbarItems.ZoomIn |
                Microsoft.Web.WebView2.Core.CoreWebView2PdfToolbarItems.ZoomOut;
            int page = _finderFilePath == filePath && _finderCurrentIndex >= 0 && _finderCurrentIndex < _finderLocations.Count
                ? _finderLocations[_finderCurrentIndex].PageNumber ?? 1
                : ViewModel?.SelectedResult?.Item.Matches.FirstOrDefault()?.PageNumber ?? 1;
            if (ViewModel?.SelectedResult?.FullPath != filePath ||
                (_pdfTextFinderMode && (ViewModel?.IsContentIndexingEnabled ?? false))) return;
            PdfWebView.Source = new Uri(new Uri(filePath).AbsoluteUri + $"#page={page}&view=FitH");
            PdfWebView.ZoomFactor = _previewZoom;
        }
        catch
        {
            PdfWebView.Visibility = Visibility.Collapsed;
            TextPreviewScrollViewer.Visibility = Visibility.Visible;
        }
    }

    public void ApplyCurrentTheme()
    {
        string choice = Services.SettingsService.Current.Theme;
        bool isDark = choice == "Dark" || (choice != "Light" && ThemeManager.IsSystemInDarkMode());
        var themeUri = new Uri("pack://application:,,,/CariCepat;component/Themes/" + (isDark ? "DarkTheme.xaml" : "LightTheme.xaml"), UriKind.Absolute);
        Resources.MergedDictionaries.Clear();
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = themeUri });
        if (System.Windows.Application.Current?.Resources?.MergedDictionaries is { Count: > 0 } dictionaries)
            dictionaries[0] = new ResourceDictionary { Source = themeUri };
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero) ThemeManager.ApplyDwmDarkMode(handle, isDark);
    }

    private void ForceForegroundAndFocus()
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        IntPtr hWnd = helper.Handle;
        if (hWnd != IntPtr.Zero)
        {
            IntPtr foreHwnd = GetForegroundWindow();
            uint foreThread = GetWindowThreadProcessId(foreHwnd, out _);
            uint currentThread = GetCurrentThreadId();

            bool attached = false;
            try
            {
                LockSetForegroundWindow(LSFW_UNLOCK);

                if (foreThread != currentThread && foreThread != 0)
                {
                    attached = AttachThreadInput(currentThread, foreThread, true);
                }

                // Simulate ALT tap to legally satisfy Windows foreground lock check
                keybd_event(0x12, 0, 0, UIntPtr.Zero); // VK_MENU KEYDOWN
                keybd_event(0x12, 0, 2, UIntPtr.Zero); // VK_MENU KEYUP

                ShowWindow(hWnd, SW_SHOW);
                SetWindowPos(hWnd, (ViewModel?.IsPreviewVisible ?? ShowInTaskbar) ? new IntPtr(-2) : HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
                SetFocus(hWnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(currentThread, foreThread, false);
                }
            }
        }

        // Release any stuck Alt key state from the hotkey press so subsequent keys aren't treated as Alt+key
        keybd_event(0x12, 0, 2, UIntPtr.Zero); // VK_MENU KEYEVENTF_KEYUP

        SearchInputBox.Focus();
        Keyboard.Focus(SearchInputBox);

        if (!string.IsNullOrEmpty(SearchInputBox.Text))
        {
            _hasPendingTextSelection = true;
            SearchInputBox.SelectAll();
        }
        else
        {
            _hasPendingTextSelection = false;
            SearchInputBox.CaretIndex = 0;
        }

        _keyboardHook?.MarkWindowFocused();
    }

    public void FocusSearchBar()
    {
        ForceForegroundAndFocus();
    }

    public void ToggleVisibility()
    {
        if (Visibility == Visibility.Visible && IsActive)
        {
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            Hide();
        }
        else
        {
            _indexUiTimer.Start();
            ApplyCurrentTheme();
            Topmost = false;
            Topmost = !(ViewModel?.IsPreviewVisible ?? ShowInTaskbar);
            Show();
            WindowState = WindowState.Normal;
            Activate();
            FocusSearchBar();
            UpdateNativePreview();
        }
    }

    public void ShowAndFocus()
    {
        ApplyCurrentTheme();
        UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        Topmost = false;
        Topmost = !(ViewModel?.IsPreviewVisible ?? ShowInTaskbar);
        Show();
        WindowState = WindowState.Normal;
        Activate();
        FocusSearchBar();
        UpdateNativePreview();
    }

    private void TogglePreview_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.TogglePreview();
        UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        UpdateNativePreview();
        FocusSearchBar();
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if ((ViewModel?.IsPreviewVisible ?? ShowInTaskbar) || _auxiliaryDialogOpen) return;
        // Changing ShowInTaskbar can recreate the HWND. Decide after the mode transition
        // and focus restoration finish, rather than hiding during the transient activation loss.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (IsActive || (ViewModel?.IsPreviewVisible ?? ShowInTaskbar) || _auxiliaryDialogOpen) return;
            Topmost = false;
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            Hide();
        });
    }

    private bool _isRecordingHotkey = false;

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_isRecordingHotkey)
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (key == Key.Escape)
            {
                _isRecordingHotkey = false;
                UpdateHotkeyBadge();
                return;
            }

            if (key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftCtrl || key == Key.RightCtrl ||
                key == Key.LeftShift || key == Key.RightShift ||
                key == Key.LWin || key == Key.RWin ||
                key == Key.None)
            {
                return;
            }

            var mods = new System.Collections.Generic.List<string>();
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods.Add("Ctrl");
            if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods.Add("Alt");
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods.Add("Shift");
            if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods.Add("Win");

            if (mods.Count == 0) return;

            var s = Services.SettingsService.Current;
            s.HotkeyModifiers = string.Join("+", mods);
            s.HotkeyKey = key.ToString();
            Services.SettingsService.Save(s);

            _isRecordingHotkey = false;
            UpdateHotkeyBadge();
            return;
        }

        if (e.Key == Key.Escape)
        {
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            Hide();
            e.Handled = true;
            return;
        }

        // Ctrl + F to focus search bar and select all text
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchInputBox?.Focus();
            if (!string.IsNullOrEmpty(SearchInputBox?.Text))
            {
                SearchInputBox.SelectAll();
            }
            e.Handled = true;
            return;
        }

        // Ctrl + P to toggle preview panel
        if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ViewModel?.TogglePreview();
            UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
            UpdateNativePreview();
            FocusSearchBar();
            e.Handled = true;
            return;
        }

        // Keyboard scrolling for preview pane (PageUp/PageDown, Ctrl+Up/Down, Ctrl+Home/End)
        if (ViewModel?.IsPreviewVisible == true && TextPreviewScrollViewer.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.PageDown)
            {
                double step = TextPreviewScrollViewer.ViewportHeight > 0 ? TextPreviewScrollViewer.ViewportHeight * 0.85 : 200;
                TextPreviewScrollViewer.ScrollToVerticalOffset(TextPreviewScrollViewer.VerticalOffset + step);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.PageUp)
            {
                double step = TextPreviewScrollViewer.ViewportHeight > 0 ? TextPreviewScrollViewer.ViewportHeight * 0.85 : 200;
                TextPreviewScrollViewer.ScrollToVerticalOffset(TextPreviewScrollViewer.VerticalOffset - step);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (e.Key == Key.Down)
                {
                    TextPreviewScrollViewer.ScrollToVerticalOffset(TextPreviewScrollViewer.VerticalOffset + 48);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Up)
                {
                    TextPreviewScrollViewer.ScrollToVerticalOffset(TextPreviewScrollViewer.VerticalOffset - 48);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Home)
                {
                    TextPreviewScrollViewer.ScrollToTop();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.End)
                {
                    TextPreviewScrollViewer.ScrollToBottom();
                    e.Handled = true;
                    return;
                }
            }
        }

        if (e.Key == Key.Down)
        {
            if (ViewModel != null && ViewModel.Results.Count > 0)
            {
                int currentIndex = ViewModel.SelectedResult != null ? ViewModel.Results.IndexOf(ViewModel.SelectedResult) : -1;
                if (currentIndex < ViewModel.Results.Count - 1)
                {
                    ViewModel.SelectedResult = ViewModel.Results[currentIndex + 1];
                    ResultsListBox.ScrollIntoView(ViewModel.SelectedResult);
                }
            }
            e.Handled = true;
            return;
        }
        else if (e.Key == Key.Up)
        {
            if (ViewModel != null && ViewModel.Results.Count > 0)
            {
                int currentIndex = ViewModel.SelectedResult != null ? ViewModel.Results.IndexOf(ViewModel.SelectedResult) : -1;
                if (currentIndex > 0)
                {
                    ViewModel.SelectedResult = ViewModel.Results[currentIndex - 1];
                    ResultsListBox.ScrollIntoView(ViewModel.SelectedResult);
                }
            }
            e.Handled = true;
            return;
        }

        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;

        // Jangan cegat shortcut copy standar pada text box
        bool isInputFocused = SearchInputBox.IsKeyboardFocusWithin || SearchInputBox.IsFocused;

        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                // Ctrl + Shift + Enter: Run as Administrator
                ContextRunAsAdmin_Click(this, new RoutedEventArgs());
                Hide();
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                // Ctrl + Enter: Open parent folder
                ShellLauncher.OpenParentFolder(selected.FullPath);
                Hide();
            }
            else
            {
                // Enter: Open file or launch app & record usage frequency
                bool opened = ShellLauncher.Open(selected.FullPath);
                if (opened)
                {
                    QuickFind.LocalData.UsageTracker.Instance.RecordLaunch(selected.FullPath);
                    QuickFind.LocalData.ImpactTelemetryTracker.Instance.RecordLaunch();
                    Hide();
                }
            }
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            // Ctrl + Shift + C: Copy full path
            Clipboard.SetText(selected.FullPath);
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && (!isInputFocused || SearchInputBox.SelectionLength == 0))
        {
            // Ctrl + C on search results (or when no text is selected in search box): Copy actual file
            CopyFileToClipboard(selected.FullPath);
            e.Handled = true;
        }
    }

    private System.Windows.Point _dragStartPoint;
    private bool _isDragging = false;

    private void ResultsListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStartPoint = e.GetPosition(null);
        _isDragging = false;
    }

    private void ResultsListBox_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _isDragging) return;

        Point currentPoint = e.GetPosition(null);
        Vector diff = _dragStartPoint - currentPoint;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            // Ambil item yang sedang di-klik/hover
            var originalSource = e.OriginalSource as DependencyObject;
            var listBoxItem = FindVisualParent<ListBoxItem>(originalSource);

            ResultItemViewModel? item = null;
            if (listBoxItem != null)
            {
                item = listBoxItem.DataContext as ResultItemViewModel;
            }
            item ??= ViewModel?.SelectedResult;

            if (item != null && !string.IsNullOrWhiteSpace(item.FullPath) && (File.Exists(item.FullPath) || Directory.Exists(item.FullPath)))
            {
                _isDragging = true;
                try
                {
                    var dataObject = new DataObject(DataFormats.FileDrop, new string[] { item.FullPath });
                    DragDrop.DoDragDrop(ResultsListBox, dataObject, DragDropEffects.Copy | DragDropEffects.Link);
                }
                finally
                {
                    _isDragging = false;
                }
            }
        }
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T parent) return parent;
            child = System.Windows.Media.VisualTreeHelper.GetParent(child);
        }
        return null;
    }

    private void ContextOpen_Click(object sender, RoutedEventArgs e)
    {
        OpenSelectedItem();
    }

    private void ListBoxItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem item && item.DataContext is ResultItemViewModel result)
        {
            if (ViewModel != null)
            {
                ViewModel.SelectedResult = result;
            }
            OpenSelectedItem();
            e.Handled = true;
        }
    }

    private void OpenSelectedItem()
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        bool opened = ShellLauncher.Open(selected.FullPath);
        if (opened)
        {
            QuickFind.LocalData.UsageTracker.Instance.RecordLaunch(selected.FullPath);
            QuickFind.LocalData.ImpactTelemetryTracker.Instance.RecordLaunch();
            Hide();
        }
    }

    private void ContextOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        ShellLauncher.OpenParentFolder(selected.FullPath);
        Hide();
    }

    private void ContextCopyPath_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        Clipboard.SetText(selected.FullPath);
    }

    private void ContextCopyFile_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        CopyFileToClipboard(selected.FullPath);
    }

    private void BadgePreview_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.TogglePreview();
        UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        UpdateNativePreview();
        FocusSearchBar();
    }

    private void BadgeOpen_Click(object sender, MouseButtonEventArgs e)
    {
        OpenSelectedItem();
    }

    private void BadgeOpenFolder_Click(object sender, MouseButtonEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        ShellLauncher.OpenParentFolder(selected.FullPath);
        Hide();
    }

    private void BadgeCopyPath_Click(object sender, MouseButtonEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        Clipboard.SetText(selected.FullPath);
    }

    private void BadgeCopyFile_Click(object sender, MouseButtonEventArgs e)
    {
        var selected = ViewModel?.SelectedResult;
        if (selected == null) return;
        CopyFileToClipboard(selected.FullPath);
    }

    private void BadgeSettings_Click(object sender, MouseButtonEventArgs e)
    {
        var settingsWin = new SettingsWindow { Owner = this };
        settingsWin.ShowDialog();
    }

    public void UpdateHotkeyBadge()
    {
        // Hotkey badge moved to SettingsWindow for a cleaner main UI
    }

    public bool ReconfigureGlobalHotkey(int vkCode, bool alt, bool ctrl, bool shift, bool win)
    {
        IsGlobalHotkeyRegistered = _hotkeyManager.Reconfigure(vkCode, alt, ctrl, shift, win);
        return IsGlobalHotkeyRegistered;
    }

    private static void CopyFileToClipboard(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var files = new System.Collections.Specialized.StringCollection { path };
            Clipboard.SetFileDropList(files);
        }
        catch
        {
            // Fallback to text copy if shell file drop fails
            Clipboard.SetText(path);
        }
    }

    private double _previewZoom = Math.Clamp(Services.SettingsService.Current.PreviewZoom, 0.5, 3.0);

    private void ApplyPreviewZoom(double newZoom, bool save = true)
    {
        _previewZoom = Math.Clamp(newZoom, 0.5, 3.0);
        if (save && Math.Abs(Services.SettingsService.Current.PreviewZoom - _previewZoom) > 0.001)
        {
            Services.SettingsService.Current.PreviewZoom = _previewZoom;
            Services.SettingsService.Save(Services.SettingsService.Current);
        }
        if (PreviewScaleTransform != null)
        {
            PreviewScaleTransform.ScaleX = _previewZoom;
            PreviewScaleTransform.ScaleY = _previewZoom;
        }
        if (NativePreviewHost != null)
        {
            if (Math.Abs(_previewZoom - 1.0) < 0.01)
            {
                NativePreviewHost.Width = double.NaN;
                NativePreviewHost.Height = double.NaN;
            }
            else
            {
                NativePreviewHost.Width = 420 * _previewZoom;
                NativePreviewHost.Height = 440 * _previewZoom;
            }
        }
        if (PdfWebView != null && PdfWebView.CoreWebView2 != null)
        {
            PdfWebView.ZoomFactor = _previewZoom;
            _ = PdfWebView.CoreWebView2.ExecuteScriptAsync(
                "setTimeout(() => { const el = document.scrollingElement || document.documentElement; if (el && el.scrollWidth > el.clientWidth) { el.scrollLeft = (el.scrollWidth - el.clientWidth) / 2; } }, 30);");
        }
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ApplyPreviewZoom(_previewZoom + 0.15);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ApplyPreviewZoom(_previewZoom - 0.15);

    private void ZoomReset_Click(object sender, MouseButtonEventArgs e) => ApplyPreviewZoom(1.0);

    private void OnThreadFilterMessage(ref System.Windows.Interop.MSG msg, ref bool handled)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        const int WM_MOUSEHWHEEL = 0x020E;
        const long MK_CONTROL = 0x0008;
        if (msg.message == WM_MOUSEHWHEEL && IsVisible && ViewModel?.IsPreviewVisible == true)
        {
            long wParam = msg.wParam.ToInt64();
            int delta = (short)((wParam >> 16) & 0xFFFF);
            var sv = FindVisualChild<System.Windows.Controls.ScrollViewer>(this);
            if (sv != null && sv.ScrollableWidth > 0)
            {
                sv.ScrollToHorizontalOffset(sv.HorizontalOffset + (delta > 0 ? 40 : -40));
                handled = true;
                return;
            }
        }
        if (msg.message == WM_MOUSEWHEEL && IsVisible)
        {
            long wParam = msg.wParam.ToInt64();
            int delta = (short)((wParam >> 16) & 0xFFFF);

            if (ViewModel?.IsPreviewVisible == true && ((wParam & MK_CONTROL) != 0 || (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control))
            {
                ApplyPreviewZoom(_previewZoom + (delta > 0 ? 0.1 : -0.1));
                handled = true;
                return;
            }

            if (ResultsListBox.IsMouseOver)
            {
                var sv = FindVisualChild<System.Windows.Controls.ScrollViewer>(ResultsListBox);
                if (sv != null)
                {
                    sv.ScrollToVerticalOffset(sv.VerticalOffset - (delta / 120.0) * 3.0);
                    handled = true;
                }
            }
            else if (TextPreviewScrollViewer.IsMouseOver && TextPreviewScrollViewer.Visibility == Visibility.Visible)
            {
                TextPreviewScrollViewer.ScrollToVerticalOffset(TextPreviewScrollViewer.VerticalOffset - (delta / 120.0) * 40.0);
                handled = true;
            }
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var result = FindVisualChild<T>(child);
            if (result != null) return result;
        }
        return null;
    }

    private void PreviewBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            ApplyPreviewZoom(_previewZoom + (e.Delta > 0 ? 0.1 : -0.1));
            e.Handled = true;
        }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private void EnableAcrylicBlur()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            // DWMWA_SYSTEMBACKDROP_TYPE (38) = DWMSBT_TRANSIENTWINDOW (3 = Acrylic)
            int backdropType = 3;
            DwmSetWindowAttribute(hwnd, 38, ref backdropType, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows versions
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        _keyboardHook?.MarkWindowHidden();
        _previewControl?.UnloadPreview();
        Hide();
    }

    private void CloseBadge_Click(object sender, MouseButtonEventArgs e)
    {
        _keyboardHook?.MarkWindowHidden();
        _previewControl?.UnloadPreview();
        Hide();
    }

    private void FilterPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string category && ViewModel != null)
        {
            ViewModel.ActiveCategoryFilter = category;
            var buttons = new[] { FilterAllBtn, FilterAppBtn, FilterFileBtn, FilterFolderBtn, FilterDocBtn };
            foreach (var b in buttons)
            {
                if (b?.Template?.FindName("PillBorder", b) is System.Windows.Controls.Border border &&
                    b.Template.FindName("PillText", b) is System.Windows.Controls.TextBlock text)
                {
                    bool isActive = b == btn;
                    if (isActive)
                    {
                        border.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "AccentBlue");
                        text.Foreground = System.Windows.Media.Brushes.White;
                    }
                    else
                    {
                        border.Background = System.Windows.Media.Brushes.Transparent;
                        text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SubtitleText");
                    }
                    text.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Medium;
                }
            }
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.QueryText = string.Empty;
        }
        SearchInputBox.Focus();
    }

    private void CopyCalculatorResult_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && !string.IsNullOrEmpty(ViewModel.CalculatorResultText))
        {
            string val = ViewModel.CalculatorResultText.TrimStart('=', ' ');
            System.Windows.Clipboard.SetText(val);
            ViewModel.StatusText = $"Hasil disalin: {val}";
        }
        SearchInputBox.Focus();
    }

    private void ContextRunAsAdmin_Click(object sender, RoutedEventArgs e)
    {
        var item = ViewModel?.SelectedResult;
        if (item == null || string.IsNullOrWhiteSpace(item.FullPath)) return;

        try
        {
            System.Diagnostics.ProcessStartInfo psi;
            if (item.FullPath.Contains('!') && !System.IO.File.Exists(item.FullPath))
            {
                // Windows Store / UWP App (AUMID)
                psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c start \"\" \"shell:AppsFolder\\{item.FullPath}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                };
            }
            else
            {
                psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = item.FullPath,
                    UseShellExecute = true,
                    Verb = "runas"
                };
            }
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex)
        {
            if (ViewModel != null)
            {
                ViewModel.StatusText = $"Gagal Run as Administrator: {ex.Message}";
            }
        }
    }
}
