using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickFind.ApplicationCore.Models;
using QuickFind.WindowsIntegration.Shell;

namespace QuickFind.Presentation.ViewModels;

public class ResultItemViewModel : INotifyPropertyChanged
{
    public SearchResultItem Item { get; private set; }
    public void UpdateSearchItem(SearchResultItem item)
    {
        Item = item;
        OnPropertyChanged(nameof(Title)); OnPropertyChanged(nameof(Subtitle)); OnPropertyChanged(nameof(MatchSummary));
    }
    public string Title => Item.Title;
    public string Subtitle => Item.Subtitle;
    public string FullPath => Item.FullPath;
    public SearchResultType Type => Item.Type;
    public string MatchSummary => Item.MatchCount > 0 ? $"{Item.MatchCount} kecocokan • {Item.Matches[0].Location}" : "";

    public string BadgeText => Type switch
    {
        SearchResultType.Application => "APP",
        SearchResultType.WindowsSetting => "SETTING",
        SearchResultType.Folder => "FOLDER",
        _ => GetExtensionBadge(Item.FullPath)
    };

    public string BadgeBackground => Type switch
    {
        SearchResultType.Application => "#1E3A8A",    // Deep Indigo/Blue
        SearchResultType.WindowsSetting => "#064E3B", // Deep Emerald
        SearchResultType.Folder => "#78350F",         // Warm Amber
        _ => "#1F242C"                               // Sleek Slate
    };

    public string BadgeForeground => Type switch
    {
        SearchResultType.Application => "#60A5FA",    // Electric Blue
        SearchResultType.WindowsSetting => "#34D399", // Emerald Green
        SearchResultType.Folder => "#FBBF24",         // Golden Amber
        _ => "#94A3B8"                               // Soft Zinc
    };

    public int LaunchCount => QuickFind.LocalData.UsageTracker.Instance.GetLaunchCount(Item.FullPath);
    public bool IsFrequent => LaunchCount > 0;
    public string DirectoryPath => Path.GetDirectoryName(Item.FullPath) ?? "";
    
    private string _fileSizeText = "";
    public string FileSizeText
    {
        get => _fileSizeText;
        private set { _fileSizeText = value; OnPropertyChanged(); }
    }

    private string _dateModifiedText = "";
    public string DateModifiedText
    {
        get => _dateModifiedText;
        private set { _dateModifiedText = value; OnPropertyChanged(); }
    }

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        private set
        {
            _icon = value;
            OnPropertyChanged();
        }
    }

    // --- Content Preview Properties ---
    private string _previewContentType = "Text";
    public string PreviewContentType
    {
        get => _previewContentType;
        private set { _previewContentType = value; OnPropertyChanged(); }
    }

    private string? _previewTextContent;
    public string? PreviewTextContent
    {
        get => _previewTextContent;
        private set { _previewTextContent = value; OnPropertyChanged(); }
    }

    private BitmapSource? _previewImageContent;
    public BitmapSource? PreviewImageContent
    {
        get => _previewImageContent;
        private set { _previewImageContent = value; OnPropertyChanged(); }
    }

    private List<FolderPreviewEntry>? _previewFolderItems;
    public List<FolderPreviewEntry>? PreviewFolderItems
    {
        get => _previewFolderItems;
        private set { _previewFolderItems = value; OnPropertyChanged(); }
    }

    private List<string>? _previewTableHeaders;
    public List<string>? PreviewTableHeaders
    {
        get => _previewTableHeaders;
        private set { _previewTableHeaders = value; OnPropertyChanged(); }
    }

    private List<List<string>>? _previewTableRows;
    public List<List<string>>? PreviewTableRows
    {
        get => _previewTableRows;
        private set { _previewTableRows = value; OnPropertyChanged(); }
    }

    private string _previewSummary = "";
    public string PreviewSummary
    {
        get => _previewSummary;
        private set { _previewSummary = value; OnPropertyChanged(); }
    }

    private static string GetExtensionBadge(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "FILE" : (ext.Length > 4 ? ext.Substring(0, 4) : ext);
    }

    public ResultItemViewModel(SearchResultItem item)
    {
        Item = item;
        _ = LoadMetadataAndIconAsync();
    }

    private async Task LoadMetadataAndIconAsync()
    {
        try
        {
            string iconPath = Item.Type == SearchResultType.WindowsSetting
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"ImmersiveControlPanel\SystemSettings.exe")
                : Item.FullPath;
            var iconTask = ShellIconExtractor.GetIconAsync(iconPath, Item.Type == SearchResultType.Folder);

            // Fetch basic file metadata
            if (Item.Type == SearchResultType.File && File.Exists(Item.FullPath))
            {
                var fi = new FileInfo(Item.FullPath);
                FileSizeText = FormatBytes(fi.Length);
                DateModifiedText = fi.LastWriteTime.ToString("dd MMM yyyy, HH:mm");
            }
            else if (Item.Type == SearchResultType.Folder && Directory.Exists(Item.FullPath))
            {
                var di = new DirectoryInfo(Item.FullPath);
                FileSizeText = "Folder";
                DateModifiedText = di.LastWriteTime.ToString("dd MMM yyyy, HH:mm");
            }
            else
            {
                FileSizeText = Item.Type switch
                {
                    SearchResultType.Application => "Windows Application",
                    SearchResultType.WindowsSetting => "Windows Settings",
                    _ => ""
                };
                DateModifiedText = "";
            }

            var icon = await iconTask;
            if (icon != null)
            {
                Icon = icon;
            }
        }
        catch
        {
        }
    }

    private bool _isPreviewLoaded = false;
    public async Task EnsurePreviewLoadedAsync()
    {
        if (_isPreviewLoaded) return;
        _isPreviewLoaded = true;

        try
        {
            var contentPreview = await FileContentPreviewExtractor.GetPreviewAsync(Item.FullPath, Item.Type == SearchResultType.Folder);
            PreviewContentType = contentPreview.ContentType;
            PreviewTextContent = contentPreview.TextContent;
            PreviewImageContent = contentPreview.ImageContent;
            if (contentPreview.FolderItems != null)
            {
                var entries = new List<FolderPreviewEntry>(contentPreview.FolderItems.Count);
                foreach (var raw in contentPreview.FolderItems)
                {
                    string cleanName = raw.Trim();
                    if (cleanName.StartsWith("📁 ") || cleanName.StartsWith("📄 "))
                        cleanName = cleanName.Substring(2).Trim();
                    else if (cleanName.StartsWith("📁") || cleanName.StartsWith("📄"))
                        cleanName = cleanName.Substring(1).Trim();

                    string childPath = System.IO.Path.Combine(Item.FullPath, cleanName);
                    var childIcon = await QuickFind.WindowsIntegration.Shell.ShellIconExtractor.GetIconAsync(childPath, System.IO.Directory.Exists(childPath));
                    entries.Add(new FolderPreviewEntry { Name = cleanName, Icon = childIcon });
                }
                PreviewFolderItems = entries;
            }
            else
            {
                PreviewFolderItems = null;
            }
            PreviewTableHeaders = contentPreview.TableHeaders;
            PreviewTableRows = contentPreview.TableRows;
            PreviewSummary = contentPreview.SummaryText;
        }
        catch
        {
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public class FolderPreviewEntry
{
    public string Name { get; set; } = string.Empty;
    public System.Windows.Media.ImageSource? Icon { get; set; }
    public bool IsPdf => Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
}
