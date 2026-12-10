using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QuickFind.Presentation.Services;

namespace QuickFind.Presentation;

public partial class SettingsWindow : Window
{
    private static readonly string[] CommonExtensions =
    {
        ".pdf", ".docx", ".xlsx", ".pptx", ".txt", ".csv",
        ".jpg", ".png", ".svg", ".mp4", ".mp3", ".zip",
        ".rar", ".exe", ".lnk", ".json", ".xml", ".md"
    };

    private string _hotkeyModifiers;
    private string _hotkeyKey;
    private readonly List<System.Windows.Controls.CheckBox> _extCheckBoxes = new();

    public SettingsWindow()
    {
        InitializeComponent();

        var s = SettingsService.Current;
        StartMinimizedCheck.IsChecked = s.StartMinimized;
        RunOnStartupCheck.IsChecked = s.RunOnStartup;

        _hotkeyModifiers = s.HotkeyModifiers;
        _hotkeyKey = s.HotkeyKey;
        UpdateHotkeyBoxText();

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

        foreach (var ext in CommonExtensions)
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = ext,
                IsChecked = savedExts.Contains(ext),
                Width = 72,
                Margin = new Thickness(0, 0, 4, 6)
            };
            cb.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "MainText");
            _extCheckBoxes.Add(cb);
            ExtensionsCheckList.Children.Add(cb);
        }

        var customExts = savedExts.Where(ext => !commonSet.Contains(ext));
        CustomExtensionsBox.Text = string.Join(", ", customExts);
        SharedFoldersBox.Text = s.SharedFolders ?? string.Empty;
        ExtensionsPanel.IsEnabled = s.ExtensionFilterMode != ExtensionFilterMode.All;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void UpdateHotkeyBoxText()
    {
        var keyText = string.Equals(_hotkeyKey, "Space", StringComparison.OrdinalIgnoreCase) ? "Spasi" : _hotkeyKey;
        HotkeyBox.Text = string.IsNullOrWhiteSpace(_hotkeyModifiers) ? keyText : $"{_hotkeyModifiers}+{keyText}";
    }

    private void HotkeyBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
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
        {
            return;
        }

        _hotkeyModifiers = string.Join("+", mods);
        _hotkeyKey = key.ToString();
        UpdateHotkeyBoxText();
    }

    private void ResetHotkey_Click(object sender, RoutedEventArgs e)
    {
        _hotkeyModifiers = "Alt";
        _hotkeyKey = "Space";
        UpdateHotkeyBoxText();
    }

    private void ExtMode_Changed(object sender, RoutedEventArgs e)
    {
        if (ExtensionsPanel != null)
        {
            ExtensionsPanel.IsEnabled = ExtAllRadio.IsChecked != true;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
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

        var newSettings = new AppSettings
        {
            StartMinimized = StartMinimizedCheck.IsChecked == true,
            RunOnStartup = RunOnStartupCheck.IsChecked == true,
            HotkeyModifiers = _hotkeyModifiers,
            HotkeyKey = _hotkeyKey,
            ExtensionFilterMode = mode,
            FilteredExtensions = string.Join(", ", selectedExts.Distinct(StringComparer.OrdinalIgnoreCase)),
            SharedFolders = SharedFoldersBox.Text.Trim(),
            WindowWidth = SettingsService.Current.WindowWidth,
            WindowHeight = SettingsService.Current.WindowHeight,
            IsPreviewVisible = SettingsService.Current.IsPreviewVisible,
            PreviewZoom = SettingsService.Current.PreviewZoom,
            Theme = SettingsService.Current.Theme,
            BackgroundIndexingEnabled = SettingsService.Current.BackgroundIndexingEnabled
        };

        SettingsService.Save(newSettings);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void SidebarNav_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.Border clicked || clicked.Tag is not string tag) return;

        var navs = new[] { NavUmum, NavHotkey, NavTampilan, NavIndeks, NavTentang };
        foreach (var nav in navs)
        {
            bool active = nav == clicked;
            nav.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(active ? "#2563EB" : "Transparent"));
            if (nav.Child is System.Windows.Controls.TextBlock tb)
            {
                if (active)
                {
                    tb.Foreground = System.Windows.Media.Brushes.White;
                }
                else
                {
                    tb.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SubtitleText");
                }
                tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }

        PanelUmum.Visibility = tag == "Umum" ? Visibility.Visible : Visibility.Collapsed;
        PanelHotkey.Visibility = tag == "Hotkey" ? Visibility.Visible : Visibility.Collapsed;
        PanelTampilan.Visibility = tag == "Tampilan" ? Visibility.Visible : Visibility.Collapsed;
        PanelIndeks.Visibility = tag == "Indeks" ? Visibility.Visible : Visibility.Collapsed;
        PanelTentang.Visibility = tag == "Tentang" ? Visibility.Visible : Visibility.Collapsed;

        switch (tag)
        {
            case "Umum":
                SectionTitleText.Text = "Umum & Startup";
                SectionSubtitleText.Text = "Atur perilaku aplikasi saat Windows dinyalakan dan mode standby";
                break;
            case "Hotkey":
                SectionTitleText.Text = "Hotkey & Pintasan";
                SectionSubtitleText.Text = "Atur kombinasi tombol cepat global untuk memanggil CariCepat";
                break;
            case "Tampilan":
                SectionTitleText.Text = "Tampilan & Preview";
                SectionSubtitleText.Text = "Konfigurasi tema dan panel pratinjau file instan";
                break;
            case "Indeks":
                SectionTitleText.Text = "Indeks & Filter File";
                SectionSubtitleText.Text = "Pilih ekstensi file yang ditampilkan atau dikecualikan dari hasil";
                break;
            case "Tentang":
                SectionTitleText.Text = "Tentang & Diagnostik";
                SectionSubtitleText.Text = "CariCepat v1.2.4 — Didukung oleh Everything SDK (.NET 9)";
                break;
        }
    }
}
