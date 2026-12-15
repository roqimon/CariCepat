using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const uint GA_ROOT = 2;
    private const uint GW_OWNER = 4;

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
    private bool _explicitOfficeFinder = false;
    private string? _lastSelectedPreviewPath;
    private LowLevelKeyboardHook? _keyboardHook;

    public void SetKeyboardHook(LowLevelKeyboardHook hook)
    {
        _keyboardHook = hook;
    }

    private bool _hasPendingTextSelection = false;
    // Karakter pertama yang ditangkap hook global (buffering Alt+Space) sudah masuk
    // ke kotak; focus berikutnya tidak boleh men-select-all dan menimpanya.
    private bool _charBufferedSinceShow = false;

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
            _charBufferedSinceShow = true;
            _hasPendingTextSelection = false;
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
        _charBufferedSinceShow = true;
        _hasPendingTextSelection = false;
    }

    public MainWindow()
    {
        InitializeComponent();
        ApplyCurrentTheme();
        _indexUiTimer.Tick += (_, _) => { ViewModel?.RefreshIndexPresentation(); UpdateEmptyState(); };
        // Bingkai DWM dimatikan: tanpa ini Windows menggambar garis/backdrop abu-abu
        // mengikuti kotak jendela sehingga sudut membulat tetap terlihat "kotak".
        SourceInitialized += (s, e) => { UpdateChromeShape(); ApplyWindowChrome(); };
        StateChanged += (s, e) => UpdateChromeShape();

        var s = Services.SettingsService.Current;
        if (s.IsPreviewVisible)
        {
            if (s.WindowWidth >= MinWidth) Width = s.WindowWidth;
            if (s.WindowHeight >= MinHeight) Height = s.WindowHeight;
        }
        else
        {
            var workArea = SystemParameters.WorkArea;
            Width = Math.Clamp(s.CompactWindowWidth, 460, Math.Max(480, workArea.Width - 48));
            Height = Math.Clamp(s.CompactWindowHeight, 340, Math.Max(360, workArea.Height - 48));
        }
        SizeChanged += (sender, args) =>
        {
            if (IsLoaded && IsVisible && args.NewSize.Width >= MinWidth && args.NewSize.Height >= MinHeight)
            {
                if (ViewModel?.IsPreviewVisible == true)
                {
                    Services.SettingsService.Current.WindowWidth = args.NewSize.Width;
                    Services.SettingsService.Current.WindowHeight = args.NewSize.Height;
                }
                else
                {
                    Services.SettingsService.Current.CompactWindowWidth = args.NewSize.Width;
                    Services.SettingsService.Current.CompactWindowHeight = args.NewSize.Height;
                }
                Services.SettingsService.Save(Services.SettingsService.Current);
            }
        };
        System.Windows.Interop.ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;
        Activated += (s, e) =>
        {
            _activatedSinceShown = true;
            // Give the activation a moment to settle before auto-hide is allowed again.
            _suppressAutoHideUntilTicks = Environment.TickCount64 + 250;
        };
        IsVisibleChanged += (s, e) =>
        {
            if (!IsVisible) _activatedSinceShown = false;
        };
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
        if (e.PropertyName == nameof(MainSearchViewModel.IsPreviewVisible))
        {
            UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        }
        else if (e.PropertyName == nameof(MainSearchViewModel.SelectedResult))
        {
            _previewDebounceCts?.Cancel();
            _previewDebounceCts = new System.Threading.CancellationTokenSource();
            var token = _previewDebounceCts.Token;

            // Debounce 60ms saat navigasi cepat Up/Down agar tidak stutter
            Task.Delay(60, token).ContinueWith(t =>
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
    private bool _activatedSinceShown;
    private long _suppressAutoHideUntilTicks;
    private readonly DispatcherTimer _indexUiTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private void UpdateWindowWidth(bool isPreviewVisible)
    {
        var area = SystemParameters.WorkArea;
        var saved = Services.SettingsService.Current;
        // Baris pencarian dibuat lebar & lapang di mode ringkas; ukuran yang pernah
        // diatur pengguna dipakai lagi selama masih masuk layar.
        double compactWidth = Math.Clamp(saved.CompactWindowWidth, 460, Math.Max(480, area.Width - 48));
        double compactHeight = Math.Clamp(saved.CompactWindowHeight, 340, Math.Max(360, area.Height - 48));
        MinWidth = isPreviewVisible ? Math.Min(900, area.Width - 32) : 460;
        MinHeight = isPreviewVisible ? 480 : 320;
        Width = isPreviewVisible ? Math.Min(1280, area.Width - 48) : compactWidth;
        Height = isPreviewVisible ? Math.Min(760, area.Height - 48) : compactHeight;
        // Keep one discoverable HWND across modes; toggling this property recreates it
        // and can turn a compact-mode transition into an unintended deactivation/hide.
        ShowInTaskbar = true;
        Topmost = !isPreviewVisible;
        ResultsColumn.Width = isPreviewVisible ? new GridLength(280) : new GridLength(1, GridUnitType.Star);
        ResultsColumn.MinWidth = isPreviewVisible ? 220 : 0;
        PreviewColumn.Width = isPreviewVisible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PaneSplitter.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        PreviewPane.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        MaximizeButton.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        ExportResultsButton.Visibility = isPreviewVisible ? Visibility.Visible : Visibility.Collapsed;
        bool inDuplicates = DuplicatesWorkspace.Visibility == Visibility.Visible;
        ModeLabel.Text = inDuplicates ? " / Duplikat" : (isPreviewVisible ? " / Pencarian" : "");
        KeyboardHints.Text = inDuplicates
            ? "Esc  Kembali ke Pencarian"
            : isPreviewVisible
                ? "↑ ↓  Navigasi     Enter  Buka     Ctrl+Enter  Lokasi     Esc  Tutup"
                : "↑ ↓  Navigasi     Enter  Buka     Ctrl+P  Lengkap";
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        if (!isPreviewVisible) ShowSearchWorkspace();
    }

    private void ShowSearchWorkspace()
    {
        SearchWorkspace.Visibility = Visibility.Visible;
        DuplicatesWorkspace.Visibility = Visibility.Collapsed;
        DuplicateToggleButton.Background = System.Windows.Media.Brushes.Transparent;
        bool isExpanded = ViewModel?.IsPreviewVisible == true;
        ModeLabel.Text = isExpanded ? " / Pencarian" : "";
        KeyboardHints.Text = isExpanded
            ? "↑ ↓  Navigasi     Enter  Buka     Ctrl+Enter  Lokasi     Esc  Tutup"
            : "↑ ↓  Navigasi     Enter  Buka     Ctrl+P  Lengkap";
    }

    private void ShowDuplicatesWorkspace()
    {
        if (ViewModel == null) return;
        SearchWorkspace.Visibility = Visibility.Collapsed;
        DuplicatesWorkspace.Visibility = Visibility.Visible;
        ViewModel.IsPreviewVisible = true;
        DuplicateToggleButton.SetResourceReference(BackgroundProperty, "ItemSelectedBackground");
        ModeLabel.Text = " / Duplikat";
        KeyboardHints.Text = "Esc  Kembali ke Pencarian";
    }

    private void ToggleDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (DuplicatesWorkspace.Visibility == Visibility.Visible)
        {
            ShowSearchWorkspace();
            FocusSearchBar();
        }
        else
        {
            ShowDuplicatesWorkspace();
        }
    }

    private void BackToSearch_Click(object sender, RoutedEventArgs e)
    {
        ShowSearchWorkspace();
        FocusSearchBar();
    }

    private void ClearScope_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.ActiveScopeFolder = null;
        FocusSearchBar();
    }

    private void JumpToDialog_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.SelectedResult == null || ViewModel.TargetFileDialogHandle == IntPtr.Zero) return;
        bool folderOnly = ViewModel.SelectedResult.Type != QuickFind.ApplicationCore.Models.SearchResultType.Folder &&
                          (Keyboard.Modifiers & ModifierKeys.Shift) == 0;
        if (FileDialogIntegrator.TryNavigateOrSelect(ViewModel.TargetFileDialogHandle, ViewModel.SelectedResult.FullPath, folderOnly))
        {
            ViewModel.TargetFileDialogHandle = IntPtr.Zero;
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            Hide();
        }
        else
        {
            ViewModel.StatusText = "Dialog File Windows tidak lagi aktif atau tidak mendukung lompat langsung.";
            ViewModel.TargetFileDialogHandle = IntPtr.Zero;
        }
    }

    private void ExportResults_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.Results.Count == 0)
        {
            if (ViewModel != null) ViewModel.StatusText = "Tidak ada hasil pencarian untuk diekspor.";
            return;
        }

        _auxiliaryDialogOpen = true;
        try
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Ekspor Hasil Pencarian CariCepat",
                FileName = $"CariCepat_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                Filter = "CSV (Excel)|*.csv|Teks Biasa|*.txt|Laporan HTML|*.html"
            };
            if (dlg.ShowDialog(this) == true)
            {
                ViewModel.ExportCurrentResults(dlg.FileName);
            }
        }
        catch (Exception ex)
        {
            if (ViewModel != null) ViewModel.StatusText = $"Gagal mengekspor: {ex.Message}";
        }
        finally
        {
            _auxiliaryDialogOpen = false;
        }
    }

    private void BrowseDuplicateFolder_Click(object sender, RoutedEventArgs e)
    {
        _auxiliaryDialogOpen = true;
        try
        {
            using var picker = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Pilih folder untuk memindai file duplikat",
                UseDescriptionForTitle = true,
                SelectedPath = ViewModel?.DuplicateScanFolder ?? string.Empty
            };
            if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK && ViewModel != null)
            {
                ViewModel.DuplicateScanFolder = picker.SelectedPath;
            }
        }
        finally
        {
            _auxiliaryDialogOpen = false;
        }
    }

    private async void ScanDuplicates_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) await ViewModel.ScanDuplicatesAsync();
    }

    private void CancelDuplicates_Click(object sender, RoutedEventArgs e) => ViewModel?.CancelDuplicateScan();

    private void DuplicateReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string path)
            ShellLauncher.OpenParentFolder(path);
    }

    private async void DuplicateDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string path || !File.Exists(path)) return;
        _auxiliaryDialogOpen = true;
        try
        {
            var confirm = System.Windows.MessageBox.Show(
                this,
                $"Pindahkan file ini ke Recycle Bin?\n\n{path}",
                "Konfirmasi Hapus Duplikat",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;

            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

            if (ViewModel != null) await ViewModel.ScanDuplicatesAsync();
        }
        catch (Exception ex)
        {
            if (ViewModel != null) ViewModel.DuplicateStatusText = $"Gagal menghapus: {ex.Message}";
        }
        finally
        {
            _auxiliaryDialogOpen = false;
        }
    }

    private void OpenSettings(string initialTab = "Umum")
    {
        _auxiliaryDialogOpen = true;
        try { new SettingsWindow(ViewModel, initialTab) { Owner = this }.ShowDialog(); }
        finally { _auxiliaryDialogOpen = false; ApplyCurrentTheme(); }
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void StatusIndex_Click(object sender, MouseButtonEventArgs e) => OpenSettings("Indeks");
    private void ClearSearchFilter_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.ResetSearchFilters();
        FocusSearchBar();
    }
    private void PreviewOpen_Click(object sender, RoutedEventArgs e) => OpenSelectedItem();
    private void PreviewFolder_Click(object sender, RoutedEventArgs e) => ShellLauncher.OpenParentFolder(ViewModel?.SelectedResult?.FullPath ?? "");
    private void UpdateEmptyState()
    {
        if (ViewModel == null) return;
        EmptyStatePanel.Visibility = ViewModel.Results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        bool emptyQuery = string.IsNullOrWhiteSpace(ViewModel.QueryText);
        // Mode lengkap sudah punya ajakan sendiri di panel pratinjau; dua pesan kosong
        // yang besar berdampingan membuat layar terasa berisik. Kolom hasil memakai
        // ajakan kecil supaya tidak terlihat kosong melompong.
        bool previewEmpty = ViewModel.Results.Count == 0 && emptyQuery && ViewModel.IsPreviewVisible;
        if (previewEmpty)
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        EmptyStateCompactPanel.Visibility = previewEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateTitle.Text = emptyQuery ? "Temukan yang Anda butuhkan" : ViewModel.IsSearching ? "Mencari dokumen…" : "Tidak ada hasil";
        EmptyStateDescription.Text = emptyQuery ? "Ketik nama file, folder, atau isi dokumen."
            : ViewModel.IsSearching ? "Hasil nama file muncul lebih dahulu, disusul isi dokumen."
            : "Coba kata lain atau periksa folder pencarian di Pengaturan → Indeks.";

        // Panel pratinjau kosong untuk item tanpa pratinjau (mis. shortcut aplikasi)
        // lebih baik menjelaskan diri daripada menyisakan kotak putih kosong.
        bool previewRenders = PdfWebView.Visibility == Visibility.Visible
            || NativePreviewHost.Visibility == Visibility.Visible
            || TextPreviewScrollViewer.Visibility == Visibility.Visible
            || ViewModel.SelectedResult?.PreviewImageContent != null
            || ViewModel.SelectedResult?.PreviewContentType is "Table" or "FolderList";
        PreviewPlaceholder.Visibility = ViewModel.HasSelectedResult && !previewRenders
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private CancellationTokenSource? _officePreviewCts;

    private void UpdateNativePreview()
    {
        var selected = ViewModel?.SelectedResult;
        _documentLoadCts?.Cancel();
        _officePreviewCts?.Cancel();
        _officePreviewCts?.Dispose();
        _officePreviewCts = null;

        if (selected == null || string.IsNullOrWhiteSpace(selected.FullPath) || (!File.Exists(selected.FullPath) && !Directory.Exists(selected.FullPath)) || !(ViewModel?.IsPreviewVisible ?? false))
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            PdfWebView.Visibility = Visibility.Collapsed;
            TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
            FinderBar.Visibility = Visibility.Collapsed;
            TogglePdfModeButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (!string.Equals(_lastSelectedPreviewPath, selected.FullPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastSelectedPreviewPath = selected.FullPath;
            _explicitOfficeFinder = false;
        }

        string ext = Path.GetExtension(selected.FullPath).ToLowerInvariant();
        // Shortcut/tautan tidak punya isi untuk dipratinjau — biarkan panel
        // menampilkan placeholder daripada kotak putih kosong.
        if (ext is ".lnk" or ".url" or ".website" or ".appref-ms")
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            PdfWebView.Visibility = Visibility.Collapsed;
            TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
            FinderBar.Visibility = Visibility.Collapsed;
            TogglePdfModeButton.Visibility = Visibility.Collapsed;
            return;
        }
        bool isDocumentWithFinder = QuickFind.SearchProviders.Documents.DocumentTextExtractor.IsSupportedForContentSearch(selected.FullPath);
        bool isOfficeDoc = OfficeHtmlPreviewRenderer.SupportsExtension(ext);
        bool preferFinder = isDocumentWithFinder && (ViewModel?.IsContentIndexingEnabled ?? false) &&
            (isOfficeDoc ? (_explicitOfficeFinder || (_pdfTextFinderMode && selected.Item.MatchCount > 0)) : _pdfTextFinderMode);

        if (preferFinder)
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

        if (isOfficeDoc)
        {
            _previewControl?.UnloadPreview();
            NativePreviewHost.Visibility = Visibility.Collapsed;
            TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
            FinderBar.Visibility = (ViewModel?.IsContentIndexingEnabled ?? false) ? Visibility.Visible : Visibility.Collapsed;
            _officePreviewCts = new CancellationTokenSource();
            _ = LoadOfficeTwoStagePreviewAsync(selected, _officePreviewCts.Token);
            return;
        }

        // Fallback jika bukan PDF / Office
        _previewControl?.UnloadPreview();
        NativePreviewHost.Visibility = Visibility.Collapsed;
        PdfWebView.Visibility = Visibility.Collapsed;
        _ = UpdatePreviewContentAsync(selected);
    }

    /// <summary>Simpan HTML pratinjau ke berkas sementara yang bisa dimuat WebView2.</summary>
    private static string WritePreviewHtmlFile(string html)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickFind", "Cache", "preview");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, $"office-{Environment.ProcessId}-{Interlocked.Increment(ref _previewHtmlSeqRef)}.html");
        File.WriteAllText(file, html, Encoding.UTF8);
        try
        {
            foreach (string old in Directory.GetFiles(dir, "office-*.html"))
            {
                if (old != file && File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddMinutes(-30))
                    File.Delete(old);
            }
        }
        catch { }
        return file;
    }

    private static int _previewHtmlSeqRef;

    private async Task LoadOfficeTwoStagePreviewAsync(
        QuickFind.Presentation.ViewModels.ResultItemViewModel selected,
        CancellationToken token)
    {
        string filePath = selected.FullPath;
        bool isDark = Services.SettingsService.Current.Theme == "Dark" ||
            (Services.SettingsService.Current.Theme != "Light" && ThemeManager.IsSystemInDarkMode());
        string? highlight = ViewModel?.ContentKeyword;
        bool htmlRendered = false;

        try
        {
            // Stage 1: Instant (<40 ms) styled HTML preview in WebView2
            string? html = await Task.Run(() => OfficeHtmlPreviewRenderer.RenderHtml(filePath, isDark, highlight), token);
            if (token.IsCancellationRequested || ViewModel?.SelectedResult != selected) return;

            if (!string.IsNullOrEmpty(html))
            {
                try
                {
                    await PdfWebView.EnsureCoreWebView2Async();
                    if (token.IsCancellationRequested || ViewModel?.SelectedResult != selected) return;
                    PdfWebView.DefaultBackgroundColor = isDark
                        ? System.Drawing.Color.FromArgb(22, 25, 31)
                        : System.Drawing.Color.FromArgb(243, 244, 246);
                    PdfWebView.Visibility = Visibility.Visible;
                    PdfWebView.ZoomFactor = _previewZoom;
                    // HTML Office bisa >1 MB; memuat dari berkas jauh lebih cepat
                    // daripada NavigateToString (yang juga dibatasi ~2 MB).
                    PdfWebView.CoreWebView2.Navigate(new Uri(WritePreviewHtmlFile(html)).AbsoluteUri);
                    htmlRendered = true;
                }
                catch
                {
                    PdfWebView.Visibility = Visibility.Collapsed;
                    await UpdatePreviewContentAsync(selected);
                }
            }
            else
            {
                await UpdatePreviewContentAsync(selected);
            }

            // Pratinjau HTML sudah tampil: jangan panggil PreviewHandler COM Office
            // (PowerPoint/Word di proses terpisah, 1-3 detik). Ini sumber utama
            // pratinjau .ppt/.pptx terasa lambat; COM hanya dipakai sebagai cadangan.
            if (htmlRendered) return;

            await Task.Delay(200, token);
            if (token.IsCancellationRequested || ViewModel?.SelectedResult != selected || _previewControl == null) return;

            int? initW = null, initH = null;
            if (NativePreviewHost.Parent is FrameworkElement hostContainer && hostContainer.ActualWidth > 1 && hostContainer.ActualHeight > 1)
            {
                var source = PresentationSource.FromVisual(hostContainer);
                double scaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
                double scaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
                initW = Math.Max(1, (int)Math.Round(hostContainer.ActualWidth * scaleX));
                initH = Math.Max(1, (int)Math.Round(hostContainer.ActualHeight * scaleY));
            }

            bool comLoaded = await _previewControl.LoadFileAsync(filePath, token, timeoutMs: 9000, initialWidthPx: initW, initialHeightPx: initH);
            if (comLoaded && !token.IsCancellationRequested && ViewModel?.SelectedResult == selected &&
                !(isOfficeDocFinderActive()))
            {
                NativePreviewHost.Width = double.NaN;
                NativePreviewHost.Height = double.NaN;
                NativePreviewHost.Visibility = Visibility.Visible;
                PdfWebView.Visibility = Visibility.Collapsed;
                TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _previewControl?.SyncRect());
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // Keep Stage 1 HTML preview visible if Stage 2 fails
        }

        bool isOfficeDocFinderActive() =>
            (ViewModel?.IsContentIndexingEnabled ?? false) && _pdfTextFinderMode && selected.Item.MatchCount > 0;
    }

    private async System.Threading.Tasks.Task UpdatePreviewContentAsync(QuickFind.Presentation.ViewModels.ResultItemViewModel selected)
    {
        await selected.EnsurePreviewLoadedAsync();
        if (ViewModel?.SelectedResult != selected) return;
        // Tipe konten (gambar/tabel/daftar folder) baru diketahui setelah ekstraksi selesai:
        // segarkan placeholder agar tidak menutupi pratinjau yang sudah siap.
        UpdateEmptyState();
        string ext = Path.GetExtension(selected.FullPath).ToLowerInvariant();
        if (QuickFind.SearchProviders.Documents.DocumentTextExtractor.IsSupportedForContentSearch(selected.FullPath) &&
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
            (QuickFind.SearchProviders.Documents.DocumentTextExtractor.IsSupportedForContentSearch(selected.FullPath) &&
             (ViewModel?.IsContentIndexingEnabled ?? false) && _pdfTextFinderMode &&
             (!OfficeHtmlPreviewRenderer.SupportsExtension(ext) || selected.Item.MatchCount > 0))) return;

        if (selected.PreviewContentType is "Image" or "FolderList")
        {
            TextPreviewScrollViewer.Visibility = Visibility.Collapsed;
            return;
        }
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
                    var document = cached ?? ViewModel?.TryLoadCachedDocument(filePath)
                        ?? QuickFind.SearchProviders.Documents.DocumentTextExtractor.Extract(filePath, token);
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
        var selected = ViewModel?.SelectedResult;
        if (selected != null && OfficeHtmlPreviewRenderer.SupportsExtension(Path.GetExtension(selected.FullPath)))
        {
            bool currentlyInFinder = TogglePdfModeButton.Content?.ToString() == "Tampilan Asli";
            _explicitOfficeFinder = !currentlyInFinder;
            _pdfTextFinderMode = !currentlyInFinder;
        }
        else
        {
            _pdfTextFinderMode = !_pdfTextFinderMode;
        }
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
            PdfWebView.ZoomFactor = Math.Abs(_previewZoom - 1.0) < 0.01 ? 1.0 : _previewZoom;
            PdfWebView.Source = new Uri(new Uri(filePath).AbsoluteUri + $"#page={page}&view=FitH");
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

        if (_charBufferedSinceShow)
        {
            // Jangan timpa karakter yang baru saja dibufferkan.
            _hasPendingTextSelection = false;
            SearchInputBox.CaretIndex = SearchInputBox.Text.Length;
            _charBufferedSinceShow = false;
        }
        else if (!string.IsNullOrEmpty(SearchInputBox.Text))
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

    private void CaptureTargetFileDialog()
    {
        if (ViewModel == null) return;
        IntPtr fore = GetForegroundWindow();
        var ownHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (fore != IntPtr.Zero && fore != ownHwnd && FileDialogIntegrator.IsStandardFileDialog(fore))
            ViewModel.TargetFileDialogHandle = fore;
        else if (fore != ownHwnd)
            ViewModel.TargetFileDialogHandle = IntPtr.Zero;
    }

    public void ToggleVisibility()
    {
        if (Visibility == Visibility.Visible && IsActive)
        {
            _officePreviewCts?.Cancel();
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            Hide();
        }
        else
        {
            CaptureTargetFileDialog();
            _indexUiTimer.Start();
            ApplyCurrentTheme();
            // Tangkap ketikan pertama walau fokus masih di aplikasi lain.
            _keyboardHook?.BeginCharBuffering();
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
        CaptureTargetFileDialog();
        ApplyCurrentTheme();
        _keyboardHook?.BeginCharBuffering();
        UpdateWindowWidth(ViewModel?.IsPreviewVisible ?? false);
        Topmost = false;
        Topmost = !(ViewModel?.IsPreviewVisible ?? ShowInTaskbar);
        Show();
        WindowState = WindowState.Normal;
        Activate();
        FocusSearchBar();
        UpdateNativePreview();
    }

    private void SetLayoutMode(bool showPreview)
    {
        if (ViewModel != null && ViewModel.IsPreviewVisible != showPreview)
        {
            ViewModel.IsPreviewVisible = showPreview;
        }

        UpdateWindowWidth(showPreview);
        UpdateNativePreview();
        FocusSearchBar();
    }

    private bool IsForegroundOwnedByThisApp()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return true;

        var own = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (own == IntPtr.Zero) return true;
        if (foreground == own) return true;

        // Child windows (WebView2, native preview handler, text boxes) belong to our tree.
        if (GetAncestor(foreground, GA_ROOT) == own) return true;

        // Menus, tooltips and other popups owned by this window.
        var owner = GetWindow(foreground, GW_OWNER);
        for (int depth = 0; owner != IntPtr.Zero && depth < 8; depth++)
        {
            if (owner == own) return true;
            owner = GetWindow(owner, GW_OWNER);
        }

        // Dialogs of this process (settings, file pickers) must not hide the search window.
        GetWindowThreadProcessId(foreground, out uint processId);
        return processId == (uint)Environment.ProcessId;
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!Services.SettingsService.Current.AutoHideOnDeactivate) return;
        if (_auxiliaryDialogOpen || _isDragging) return;
        // Never hide a window that never got focus (e.g. shown from the tray while
        // another app keeps the foreground) — that would look like a flash-and-vanish.
        if (!_activatedSinceShown) return;
        if (Environment.TickCount64 < _suppressAutoHideUntilTicks) return;

        // Focus can drop for a moment while a popup, the settings dialog or a mode
        // transition settles. Re-check on the background queue and only hide when the
        // foreground really belongs to another application.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!Services.SettingsService.Current.AutoHideOnDeactivate) return;
            if (_auxiliaryDialogOpen || _isDragging) return;
            if (!_activatedSinceShown) return;
            if (Environment.TickCount64 < _suppressAutoHideUntilTicks) return;
            if (IsForegroundOwnedByThisApp()) return;

            Topmost = false;
            _officePreviewCts?.Cancel();
            _keyboardHook?.MarkWindowHidden();
            _previewControl?.UnloadPreview();
            AppLogger.Log("AutoHide: focus moved to another application, window hidden.");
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

        // Shortcut edit standar (Ctrl+A/C/V/X/Z/Y) di kotak pencarian harus lolos
        // utuh ke TextBox, jangan dicegat handler jendela.
        if (SearchInputBox.IsKeyboardFocusWithin &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.Control &&
            e.Key is Key.A or Key.C or Key.V or Key.X or Key.Z or Key.Y)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (DuplicatesWorkspace.Visibility == Visibility.Visible)
            {
                ShowSearchWorkspace();
                FocusSearchBar();
                e.Handled = true;
                return;
            }
            _officePreviewCts?.Cancel();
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

        // Ctrl + P to toggle between compact list and preview layout
        if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetLayoutMode(!(ViewModel?.IsPreviewVisible ?? false));
            e.Handled = true;
            return;
        }

        // Ctrl + J to jump/send selected result to an active Windows Open/Save dialog
        if (e.Key == Key.J && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            JumpToDialog_Click(this, new RoutedEventArgs());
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
        SetLayoutMode(!(ViewModel?.IsPreviewVisible ?? false));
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

    private void BadgeSettings_Click(object sender, MouseButtonEventArgs e) => OpenSettings();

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
            // Keep NativePreviewHost stretched to the full preview pane; fixed dimensions shrink COM previews.
            NativePreviewHost.Width = double.NaN;
            NativePreviewHost.Height = double.NaN;
            _previewControl?.SyncRect();
        }
        if (PdfWebView != null && PdfWebView.CoreWebView2 != null)
        {
            PdfWebView.ZoomFactor = _previewZoom;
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

            if (ViewModel?.IsPreviewVisible == true && PreviewPane.IsMouseOver &&
                ((wParam & MK_CONTROL) != 0 || (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control))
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

    /// <summary>Sudut kartu jendela: besar saat normal, rata saat dimaksimalkan.</summary>
    private void UpdateChromeShape()
    {
        bool maximized = WindowState == WindowState.Maximized;
        WindowSurface.CornerRadius = new CornerRadius(maximized ? 0 : 26);
    }

    /// <summary>Hapus border, backdrop, dan bayangan sistem agar hanya kartu putih yang tampak.</summary>
    private void ApplyWindowChrome() =>
        ThemeManager.ApplyBorderlessChrome(new System.Windows.Interop.WindowInteropHelper(this).Handle);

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