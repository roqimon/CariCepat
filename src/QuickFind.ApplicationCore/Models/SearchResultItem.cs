using System;

namespace QuickFind.ApplicationCore.Models;

public enum SearchResultType
{
    File,
    Folder,
    Application,
    WindowsSetting
}

public class SearchResultItem
{
    public required string Title { get; set; }
    public required string Subtitle { get; set; }
    public required string FullPath { get; set; }
    public SearchResultType Type { get; set; }
    public ulong FileSize { get; set; }
    public DateTime? DateModified { get; set; }
    public int Score { get; set; }
    public int TotalMatchCount { get; set; }
    public int MatchCount => Math.Max(TotalMatchCount, Matches.Count);
    public System.Collections.Generic.List<DocumentMatch> Matches { get; set; } = new();
}
