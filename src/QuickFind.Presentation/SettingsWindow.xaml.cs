using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using QuickFind.Presentation.Services;
using QuickFind.Presentation.ViewModels;

namespace QuickFind.Presentation;

public partial class SettingsWindow : Window
{
    private static readonly string[] CommonExtensions =
    {
        ".pdf", ".docx", ".xlsx", ".pptx", ".txt", ".csv",
        ".jpg", ".png", ".svg", ".mp4", ".mp3", ".zip",
        ".rar", ".exe", ".lnk", ".json", ".xml", ".md"
    };

    private MainSearchViewModel? _viewModel;
    private string _hotkeyModifiers = "Alt";
    private string _hotkeyKey = "Space";
    private string _selectedTheme = "System";
    private readonly List<System.Windows.Controls.CheckBox> _extCheckBoxes = new();
    private readonly DispatcherTimer _indexUiTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _textSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _isInitializing = true;
    private bool _hasPendingTextSave;

    public SettingsWindow() : this(null, "Umum")
    {
    }

    public SettingsWindow(MainSearchViewModel? viewModel = null, string initialTab = "Umum")
    {
        _viewModel = viewModel;
        InitializeComponent();

        BuildExtensionCheckBoxes();
        LoadSettingsIntoControls(SettingsService.Current);
        ApplyWindowTheme();
        SelectTab(initialTab);

        _indexUiTimer.Tick += (_, _) => RefreshIndexControls();
        _textSaveTimer.Tick += (_, _) =>
        {
            _textSaveTimer.Stop();
            CommitPendingTextSettings();
        };

        Loaded += (_, _) =>
        {
            _viewModel ??= Owner?.DataContext as MainSearchViewModel;
            ApplyWindowTheme();
            RefreshIndexControls();
            _indexUiTimer.Start();
        };
    }

    private void BuildExtensionCheckBoxes()
    {
        ExtensionsCheckList.Children.Clear();
        _extCheckBoxes.Clear();

        foreach (var ext in CommonExtensions)
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = ext,
                Width = 72,
                Margin = new Thickness(0, 0, 4, 6)
            };
            cb.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "MainText");
            cb.Checked += LiveToggle_Changed;
            cb.Unchecked += LiveToggle_Changed;
            _extCheckBoxes.Add(cb);
            ExtensionsCheckList.Children.Add(cb);
        }
    }

    private void LoadSettingsIntoControls(AppSettings s)
    {
        _isInitializing = true;
        try
        {
            StartMinimizedCheck.IsChecked = s.StartMinimized;
            RunOnStartupCheck.IsChecked = s.RunOnStartup;
            ExplorerContextMenuCheck.IsChecked = s.ExplorerContextMenuEnabled || QuickFind.WindowsIntegration.Shell.ExplorerContextMenuRegistrar.IsRegistered();
            EnableOcrCheck.IsChecked = s.EnableOcrIndexing;
            BackgroundIndexingCheck.IsChecked = _viewModel?.BackgroundIndexingEnabled ?? s.BackgroundIndexingEnabled;

            _hotkeyModifiers = string.IsNullOrWhiteSpace(s.HotkeyModifiers) ? "Alt" : s.HotkeyModifiers;
            _hotkeyKey = string.IsNullOrWhiteSpace(s.HotkeyKey) ? "Space" : s.HotkeyKey;
            UpdateHotkeyBoxText();

            _selectedTheme = NormalizeThemeChoice(s.Theme);
            UpdateThemeOptionVisuals();

            LayoutPreviewRadio.IsChecked = s.IsPreviewVisible;
            LayoutListRadio.IsChecked = !s.IsPreviewVisible;
            AutoHideCheck.IsChecked = s.AutoHideOnDeactivate;
            ContentSearchCheck.IsChecked = _viewModel?.IsContentIndexingEnabled ?? s.ContentSearchEnabled;

            string sourceFilter = s.DefaultSourceFilter switch { "Nama" or "Isi" => s.DefaultSourceFilter, _ => "Semua" };
            SourceFilterAllRadio.IsChecked = sourceFilter == "Semua";
            SourceFilterNameRadio.IsChecked = sourceFilter == "Nama";
            SourceFilterContentRadio.IsChecked = sourceFilter == "Isi";

            string categoryFilter = s.DefaultCategoryFilter switch { "Dokumen" or "Folder" or "Aplikasi" or "File" => s.DefaultCategoryFilter, _ => "Semua" };
            CategoryFilterAllRadio.IsChecked = categoryFilter == "Semua";
            CategoryFilterDocRadio.IsChecked = categoryFilter == "Dokumen";
            CategoryFilterFolderRadio.IsChecked = categoryFilter == "Folder";
            CategoryFilterAppRadio.IsChecked = categoryFilter == "Aplikasi";
            CategoryFilterFileRadio.IsChecked = categoryFilter == "File";
            HideNoiseCheck.IsChecked = s.HideNoiseFiles;

            switch (s.ExtensionFilterMode)
            {
                case ExtensionFilterMode.IncludeOnly:
                    ExtIncludeRadio.IsChecked = true;
                    break;
                case ExtensionFilterMode.Exclude:
                    ExtExcludeRadio.IsChecked = true;
                    break;
                default:
                    ExtAllRadio.IsChecked = true;
                    break;
            }

            var savedExts = s.GetParsedExtensions();
            var commonSet = new HashSet<string>(CommonExtensions, StringComparer.OrdinalIgnoreCase);

            foreach (var cb in _extCheckBoxes)
            {
                if (cb.Content is string ext)
                    cb.IsChecked = savedExts.Contains(ext);
            }

            var customExts = savedExts.Where(ext => !commonSet.Contains(ext));
            CustomExtensionsBox.Text = string.Join(", ", customExts);
            SharedFoldersBox.Text = FormatSharedFoldersMultiline(s.SharedFolders);
            ExtensionsPanel.IsEnabled = s.ExtensionFilterMode != ExtensionFilterMode.All;
        }
        finally
        {
            _isInitializing = false;
        }
    }

    private static string NormalizeThemeChoice(string? choice) => choice switch
    {
        "Light" => "Light",
        "Dark" => "Dark",
        _ => "System"
    };

    private static string FormatSharedFoldersMultiline(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var items = raw.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine, items.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void UpdateHotkeyBoxText()
    {
        var keyText = string.Equals(_hotkeyKey, "Space", StringComparison.OrdinalIgnoreCase) ? "Spasi" : _hotkeyKey;
        HotkeyBox.Text = string.IsNullOrWhiteSpace(_hotkeyModifiers) ? keyText : $"{_hotkeyModifiers}+{keyText}";
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            Keyboard.ClearFocus();
            e.Handled = true;
            return;
        }

        e.Handled = true;

        if (key == Key.LeftAlt || key == Key.RightAlt ||
            key == Key.LeftCtrl || key == Key.RightCtrl ||
            key == Key.LeftShift || key == Key.RightShift ||
            key == Key.LWin || key == Key.RWin ||
            key == Key.None)
        {
            return;
        }

        var mods = new List<string>();
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) mods.Add("Ctrl");
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0) mods.Add("Alt");
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) mods.Add("Shift");
        if ((Keyboard.Modifiers & ModifierKeys.Windows) != 0) mods.Add("Win");

        if (mods.Count == 0)
            return;

        _hotkeyModifiers = string.Join("+", mods);
        _hotkeyKey = key.ToString();
        UpdateHotkeyBoxText();
        SaveLiveSettings($"Hotkey diperbarui ({HotkeyBox.Text})");
    }

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        _hotkeyModifiers = "Alt";
        _hotkeyKey = "Space";
        UpdateHotkeyBoxText();
        SaveLiveSettings("Hotkey direset ke Alt+Spasi");
    }

    private void ExtMode_Changed(object sender, RoutedEventArgs e)
    {
        if (ExtensionsPanel != null)
            ExtensionsPanel.IsEnabled = ExtAllRadio.IsChecked != true;

        if (!_isInitializing)
            SaveLiveSettings("Filter ekstensi disimpan");
    }

    private void SearchFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        string sourceFilter = GetSelectedSourceFilter();
        string categoryFilter = GetSelectedCategoryFilter();
        if (_viewModel != null)
        {
            _viewModel.ResultSourceFilter = sourceFilter;
            _viewModel.ActiveCategoryFilter = categoryFilter;
        }
        SaveLiveSettings("Filter pencarian diperbarui");
    }

    private string GetSelectedSourceFilter()
    {
        if (SourceFilterNameRadio.IsChecked == true) return "Nama";
        if (SourceFilterContentRadio.IsChecked == true) return "Isi";
        return "Semua";
    }

    private string GetSelectedCategoryFilter()
    {
        if (CategoryFilterDocRadio.IsChecked == true) return "Dokumen";
        if (CategoryFilterFolderRadio.IsChecked == true) return "Folder";
        if (CategoryFilterAppRadio.IsChecked == true) return "Aplikasi";
        if (CategoryFilterFileRadio.IsChecked == true) return "File";
        return "Semua";
    }

    private void LiveToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        SaveLiveSettings("Perubahan disimpan otomatis");
    }

    private void HideNoise_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool hide = HideNoiseCheck.IsChecked == true;
        SaveLiveSettings(hide ? "File cache/temp disembunyikan" : "File cache/temp ditampilkan");
        _viewModel?.RefreshSearchResults();
    }

    private void LayoutMode_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool showPreview = LayoutPreviewRadio.IsChecked == true;
        if (_viewModel != null)
        {
            _viewModel.IsPreviewVisible = showPreview;
        }
        SaveLiveSettings(showPreview ? "Mode pratinjau aktif" : "Mode daftar ringkas aktif");
    }

    private void ContentSearchCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = ContentSearchCheck.IsChecked == true;
        if (_viewModel != null)
        {
            _viewModel.IsContentIndexingEnabled = enabled;
        }
        SaveLiveSettings(enabled ? "Pencarian isi dokumen diaktifkan" : "Pencarian isi dokumen dimatikan");
    }

    private void LiveText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isInitializing) return;
        _hasPendingTextSave = true;
        SaveStatusText.Text = "● Menyimpan perubahan…";
        _textSaveTimer.Stop();
        _textSaveTimer.Start();
    }

    private void LiveText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !_hasPendingTextSave) return;
        _textSaveTimer.Stop();
        CommitPendingTextSettings();
    }

    private void CommitPendingTextSettings()
    {
        if (!_hasPendingTextSave) return;
        _hasPendingTextSave = false;
        SaveLiveSettings("Perubahan disimpan otomatis");
        RefreshIndexControls();
    }

    private void ThemeOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string choice) return;
        _selectedTheme = NormalizeThemeChoice(choice);
        UpdateThemeOptionVisuals();
        SaveLiveSettings($"Tema diubah ke {GetThemeDisplayName(_selectedTheme)}");
        ApplyWindowTheme();
        (Owner as MainWindow)?.ApplyCurrentTheme();
    }

    private static string GetThemeDisplayName(string theme) => theme switch
    {
        "Light" => "Terang",
        "Dark" => "Gelap",
        _ => "Ikut Sistem"
    };

    private void UpdateThemeOptionVisuals()
    {
        var buttons = new[]
        {
            (ThemeSystemButton, "System"),
            (ThemeLightButton, "Light"),
            (ThemeDarkButton, "Dark")
        };

        foreach (var (button, tag) in buttons)
        {
            if (button == null) continue;
            bool active = string.Equals(_selectedTheme, tag, StringComparison.OrdinalIgnoreCase);
            if (active)
            {
                button.SetResourceReference(BackgroundProperty, "ItemSelectedBackground");
                button.SetResourceReference(BorderBrushProperty, "ItemSelectedBorder");
            }
            else
            {
                button.SetResourceReference(BackgroundProperty, "PreviewBoxBackground");
                button.SetResourceReference(BorderBrushProperty, "BorderColor");
            }
        }
    }

    public void ApplyWindowTheme()
    {
        bool isDark = _selectedTheme == "Dark" || (_selectedTheme != "Light" && ThemeManager.IsSystemInDarkMode());
        var themeUri = new Uri("pack://application:,,,/CariCepat;component/Themes/" + (isDark ? "DarkTheme.xaml" : "LightTheme.xaml"), UriKind.Absolute);

        if (Resources.MergedDictionaries.Count > 0)
            Resources.MergedDictionaries[0] = new ResourceDictionary { Source = themeUri };
        else
            Resources.MergedDictionaries.Add(new ResourceDictionary { Source = themeUri });

        if (System.Windows.Application.Current?.Resources?.MergedDictionaries is { Count: > 0 } appDicts)
            appDicts[0] = new ResourceDictionary { Source = themeUri };

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero)
        {
            ThemeManager.ApplyDwmDarkMode(handle, isDark);
            ThemeManager.ApplyBorderlessChrome(handle);
        }
    }

    private void SaveLiveSettings(string statusMessage = "Perubahan disimpan otomatis")
    {
        var mode = ExtensionFilterMode.All;
        if (ExtIncludeRadio.IsChecked == true) mode = ExtensionFilterMode.IncludeOnly;
        else if (ExtExcludeRadio.IsChecked == true) mode = ExtensionFilterMode.Exclude;

        var selectedExts = _extCheckBoxes
            .Where(cb => cb.IsChecked == true && cb.Content is string)
            .Select(cb => (string)cb.Content)
            .ToList();

        if (!string.IsNullOrWhiteSpace(CustomExtensionsBox.Text))
        {
            var custom = CustomExtensionsBox.Text
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(ext => ext.StartsWith('.') ? ext : "." + ext);
            selectedExts.AddRange(custom);
        }

        var sharedFolders = string.Join(Environment.NewLine,
            (SharedFoldersBox.Text ?? string.Empty)
                .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase));

        bool explorerEnabled = ExplorerContextMenuCheck.IsChecked == true;
        var current = SettingsService.Current;
        var newSettings = new AppSettings
        {
            StartMinimized = StartMinimizedCheck.IsChecked == true,
            RunOnStartup = RunOnStartupCheck.IsChecked == true,
            HotkeyModifiers = _hotkeyModifiers,
            HotkeyKey = _hotkeyKey,
            ExtensionFilterMode = mode,
            FilteredExtensions = string.Join(", ", selectedExts.Distinct(StringComparer.OrdinalIgnoreCase)),
            SharedFolders = sharedFolders,
            WindowWidth = current.WindowWidth,
            WindowHeight = current.WindowHeight,
            IsPreviewVisible = LayoutPreviewRadio.IsChecked != false,
            AutoHideOnDeactivate = AutoHideCheck.IsChecked == true,
            ContentSearchEnabled = ContentSearchCheck.IsChecked == true,
            PreviewZoom = current.PreviewZoom,
            Theme = _selectedTheme,
            BackgroundIndexingEnabled = _viewModel?.BackgroundIndexingEnabled ?? (BackgroundIndexingCheck.IsChecked == true),
            EnableOcrIndexing = EnableOcrCheck.IsChecked == true,
            ExplorerContextMenuEnabled = explorerEnabled,
            DefaultSourceFilter = GetSelectedSourceFilter(),
            DefaultCategoryFilter = GetSelectedCategoryFilter(),
            HideNoiseFiles = HideNoiseCheck.IsChecked == true
        };

        if (current.ExplorerContextMenuEnabled != explorerEnabled)
            QuickFind.WindowsIntegration.Shell.ExplorerContextMenuRegistrar.SetEnabled(explorerEnabled);

        SettingsService.Save(newSettings);
        SaveStatusText.Text = $"✓ {statusMessage}";
    }

    private void BackgroundIndexingCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        bool enabled = BackgroundIndexingCheck.IsChecked == true;
        if (_viewModel != null)
        {
            _viewModel.BackgroundIndexingEnabled = enabled;
        }
        else
        {
            SaveLiveSettings(enabled ? "Indeks otomatis diaktifkan" : "Indeks otomatis dijeda");
        }
        RefreshIndexControls();
        SaveStatusText.Text = enabled ? "✓ Indeks otomatis diaktifkan" : "✓ Indeks otomatis dijeda";
    }

    private void StartIndex_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.StartContentIndex();
        RefreshIndexControls();
        SaveStatusText.Text = "✓ Pembaruan indeks dimulai";
    }

    private void PauseIndex_Click(object sender, RoutedEventArgs e)
    {
        _viewModel?.PauseContentIndex();
        RefreshIndexControls();
        SaveStatusText.Text = "✓ Indeks latar belakang dijeda";
    }

    private void AddIndexFolder_Click(object sender, RoutedEventArgs e)
    {
        using var picker = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Pilih folder untuk pencarian dan indeks dokumen",
            UseDescriptionForTitle = true
        };
        if (picker.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

        if (_viewModel != null)
        {
            _viewModel.AddContentFolder(picker.SelectedPath);
        }
        else
        {
            var existing = (SettingsService.Current.SharedFolders ?? string.Empty)
                .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!existing.Contains(picker.SelectedPath, StringComparer.OrdinalIgnoreCase))
                existing.Add(picker.SelectedPath);
            SettingsService.Current.SharedFolders = string.Join(Environment.NewLine, existing);
            SettingsService.Save(SettingsService.Current);
        }

        _isInitializing = true;
        SharedFoldersBox.Text = FormatSharedFoldersMultiline(SettingsService.Current.SharedFolders);
        _isInitializing = false;
        RefreshIndexControls();
        SaveStatusText.Text = "✓ Folder ditambahkan ke indeks";
    }

    private void RemoveIndexFolder_Click(object sender, RoutedEventArgs e)
    {
        if (IndexFolderList.SelectedItem is not string selectedPath) return;

        if (_viewModel != null)
        {
            _viewModel.RemoveContentFolder(selectedPath);
            if (!string.IsNullOrWhiteSpace(_viewModel.StatusText))
                SaveStatusText.Text = _viewModel.StatusText;
        }
        else
        {
            var existing = (SettingsService.Current.SharedFolders ?? string.Empty)
                .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (existing.RemoveAll(f => f.Equals(selectedPath, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                SettingsService.Current.SharedFolders = string.Join(Environment.NewLine, existing);
                SettingsService.Save(SettingsService.Current);
                SaveStatusText.Text = "✓ Folder tambahan dihapus";
            }
            else
            {
                SaveStatusText.Text = "Folder bawaan tetap aktif; hanya folder tambahan yang dapat dihapus.";
            }
        }

        _isInitializing = true;
        SharedFoldersBox.Text = FormatSharedFoldersMultiline(SettingsService.Current.SharedFolders);
        _isInitializing = false;
        RefreshIndexControls();
    }

    private void RefreshIndexControls()
    {
        if (_viewModel != null)
        {
            _viewModel.RefreshIndexPresentation();
            IndexStateText.Text = _viewModel.ContentIndexState;
            IndexSummaryText.Text = _viewModel.ContentIndexSummary;
            IndexProgressBar.Visibility = _viewModel.IsContentIndexRunning ? Visibility.Visible : Visibility.Collapsed;

            _isInitializing = true;
            BackgroundIndexingCheck.IsChecked = _viewModel.BackgroundIndexingEnabled;
            _isInitializing = false;

            PauseIndexButton.IsEnabled = _viewModel.BackgroundIndexingEnabled;
            StartIndexButton.IsEnabled = true;

            var selectedFolder = IndexFolderList.SelectedItem as string;
            var folders = _viewModel.ContentFolders;
            if (!SequenceEqualsStrings(IndexFolderList.ItemsSource as IEnumerable<string>, folders))
            {
                IndexFolderList.ItemsSource = folders;
                if (selectedFolder != null && folders.Contains(selectedFolder, StringComparer.OrdinalIgnoreCase))
                    IndexFolderList.SelectedItem = selectedFolder;
            }

            var errors = _viewModel.ContentIndexErrors;
            IndexErrorsList.ItemsSource = errors;
            ContentIndexErrorsExpander.Header = $"Dokumen tidak dapat dibaca ({errors.Count:N0})";
        }
        else
        {
            var fallbackFolders = GetFallbackFoldersList();
            IndexStateText.Text = SettingsService.Current.BackgroundIndexingEnabled ? "Pemantauan latar belakang aktif" : "Indeks dijeda";
            IndexSummaryText.Text = $"{fallbackFolders.Count} folder dikonfigurasi";
            IndexProgressBar.Visibility = Visibility.Collapsed;
            StartIndexButton.IsEnabled = false;
            PauseIndexButton.IsEnabled = false;
            IndexFolderList.ItemsSource = fallbackFolders;
            IndexErrorsList.ItemsSource = Array.Empty<KeyValuePair<string, string>>();
            ContentIndexErrorsExpander.Header = "Dokumen tidak dapat dibaca (0)";
        }
    }

    private static bool SequenceEqualsStrings(IEnumerable<string>? a, IReadOnlyList<string> b)
    {
        if (a == null) return false;
        return a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> GetFallbackFoldersList()
    {
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
        };
        folders.AddRange((SettingsService.Current.SharedFolders ?? string.Empty)
            .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return folders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        _textSaveTimer.Stop();
        _hasPendingTextSave = false;

        var current = SettingsService.Current;
        var defaults = new AppSettings
        {
            StartMinimized = true,
            RunOnStartup = false,
            HotkeyModifiers = "Alt",
            HotkeyKey = "Space",
            ExtensionFilterMode = ExtensionFilterMode.All,
            FilteredExtensions = string.Empty,
            SharedFolders = current.SharedFolders,
            WindowWidth = current.WindowWidth,
            WindowHeight = current.WindowHeight,
            IsPreviewVisible = true,
            AutoHideOnDeactivate = true,
            ContentSearchEnabled = false,
            PreviewZoom = current.PreviewZoom,
            Theme = "System",
            BackgroundIndexingEnabled = true,
            EnableOcrIndexing = false,
            ExplorerContextMenuEnabled = false,
            DefaultSourceFilter = "Semua",
            DefaultCategoryFilter = "Semua",
            HideNoiseFiles = true
        };

        if (current.ExplorerContextMenuEnabled)
            QuickFind.WindowsIntegration.Shell.ExplorerContextMenuRegistrar.SetEnabled(false);

        SettingsService.Save(defaults);
        LoadSettingsIntoControls(defaults);
        if (_viewModel != null)
        {
            _viewModel.BackgroundIndexingEnabled = true;
            _viewModel.ResultSourceFilter = "Semua";
            _viewModel.ActiveCategoryFilter = "Semua";
            _viewModel.IsPreviewVisible = true;
            _viewModel.IsContentIndexingEnabled = false;
        }

        ApplyWindowTheme();
        (Owner as MainWindow)?.ApplyCurrentTheme();
        RefreshIndexControls();
        SaveStatusText.Text = "✓ Pengaturan dikembalikan ke default";
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CommitPendingTextSettings();
        Close();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !HotkeyBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            Close_Click(this, new RoutedEventArgs());
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _indexUiTimer.Stop();
        _textSaveTimer.Stop();
        CommitPendingTextSettings();
    }

    private void SidebarNav_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border clicked && clicked.Tag is string tag)
            SelectTab(tag);
    }

    public void SelectTab(string tag)
    {
        var navs = new[] { NavUmum, NavHotkey, NavTampilan, NavIndeks, NavTentang };
        string normalized = tag switch
        {
            "Hotkey" or "Tampilan" or "Indeks" or "Tentang" => tag,
            _ => "Umum"
        };

        foreach (var nav in navs)
        {
            bool active = string.Equals(nav.Tag as string, normalized, StringComparison.OrdinalIgnoreCase);
            if (active)
                nav.SetResourceReference(Border.BackgroundProperty, "ItemSelectedBackground");
            else
                nav.Background = System.Windows.Media.Brushes.Transparent;

            if (nav.Child is StackPanel panel)
            {
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    if (panel.Children[i] is TextBlock tb)
                    {
                        if (active)
                            tb.SetResourceReference(TextBlock.ForegroundProperty, "AccentBlue");
                        else
                            tb.SetResourceReference(TextBlock.ForegroundProperty, "SubtitleText");

                        if (i == 1)
                            tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                    }
                }
            }
        }

        PanelUmum.Visibility = normalized == "Umum" ? Visibility.Visible : Visibility.Collapsed;
        PanelHotkey.Visibility = normalized == "Hotkey" ? Visibility.Visible : Visibility.Collapsed;
        PanelTampilan.Visibility = normalized == "Tampilan" ? Visibility.Visible : Visibility.Collapsed;
        PanelIndeks.Visibility = normalized == "Indeks" ? Visibility.Visible : Visibility.Collapsed;
        PanelTentang.Visibility = normalized == "Tentang" ? Visibility.Visible : Visibility.Collapsed;

        switch (normalized)
        {
            case "Umum":
                SectionTitleText.Text = "Umum & Startup";
                SectionSubtitleText.Text = "Atur perilaku aplikasi saat Windows dinyalakan dan integrasi Explorer";
                break;
            case "Hotkey":
                SectionTitleText.Text = "Hotkey & Pintasan";
                SectionSubtitleText.Text = "Atur kombinasi tombol cepat global untuk memanggil QuickFind";
                break;
            case "Tampilan":
                SectionTitleText.Text = "Tampilan & Preview";
                SectionSubtitleText.Text = "Pilih tema tampilan (default mengikuti sistem) dan informasi preview";
                break;
            case "Indeks":
                SectionTitleText.Text = "Indeks & Filter File";
                SectionSubtitleText.Text = "Kelola folder indeks konten secara live dan filter ekstensi file";
                RefreshIndexControls();
                break;
            case "Tentang":
                SectionTitleText.Text = "Tentang & Diagnostik";
                SectionSubtitleText.Text = "QuickFind v1.2.4 — Didukung oleh Everything SDK (.NET 9)";
                break;
        }
    }
}
