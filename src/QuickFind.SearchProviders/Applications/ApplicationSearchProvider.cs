using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickFind.ApplicationCore.Interfaces;
using QuickFind.ApplicationCore.Models;
using QuickFind.LocalData;

namespace QuickFind.SearchProviders.Applications;

public class ApplicationSearchProvider : ISearchProvider
{
    public string Name => "Applications";

    private readonly List<SearchResultItem> _cachedApps = new();
    private readonly object _lock = new();
    private bool _isInitialized = false;

    public ApplicationSearchProvider()
    {
    }

    public void RefreshCache()
    {
        lock (_lock)
        {
            _cachedApps.Clear();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Indeks aplikasi klasik Start Menu (.lnk)
            var startMenuPaths = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };

            foreach (var basePath in startMenuPaths)
            {
                if (!Directory.Exists(basePath)) continue;

                try
                {
                    var shortcuts = Directory.GetFiles(basePath, "*.lnk", SearchOption.AllDirectories);
                    foreach (var sc in shortcuts)
                    {
                        var fileName = Path.GetFileNameWithoutExtension(sc);
                        if (seenNames.Contains(fileName)) continue;

                        seenNames.Add(fileName);
                        _cachedApps.Add(new SearchResultItem
                        {
                            Title = fileName,
                            Subtitle = sc,
                            FullPath = sc,
                            Type = SearchResultType.Application,
                            Score = 100
                        });
                    }
                }
                catch
                {
                    // Ignore directory read permissions
                }
            }

            // 2. Indeks aplikasi Windows Store / UWP (WhatsApp, Spotify, Calculator, dll.) via shell:AppsFolder
            try
            {
                IndexUwpApplications(seenNames);
            }
            catch
            {
                // Fallback graceful jika COM gagal
            }

            _isInitialized = true;
        }
    }

    private void IndexUwpApplications(HashSet<string> seenNames)
    {
        if (!OperatingSystem.IsWindows()) return;
        Type? shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType == null) return;
        object? shell = Activator.CreateInstance(shellType);
        if (shell == null) return;

        object? folder = shellType.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { "shell:AppsFolder" });
        if (folder == null) return;

        object? items = folder.GetType().InvokeMember("Items", System.Reflection.BindingFlags.InvokeMethod, null, folder, null);
        if (items == null) return;

        int count = (int)items.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, items, null)!;

        for (int i = 0; i < count; i++)
        {
            try
            {
                object? item = items.GetType().InvokeMember("Item", System.Reflection.BindingFlags.InvokeMethod, null, items, new object[] { i });
                if (item == null) continue;

                string? name = (string?)item.GetType().InvokeMember("Name", System.Reflection.BindingFlags.GetProperty, null, item, null);
                string? path = (string?)item.GetType().InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, item, null);

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path)) continue;

                // Hanya ambil jika belum ada di list (hindari duplikasi dengan .lnk Start Menu)
                if (seenNames.Contains(name)) continue;

                // Jika path mengandung '!' itu adalah tanda khas UWP / Windows Store App (AUMID)
                // Contoh: 5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App
                seenNames.Add(name);
                _cachedApps.Add(new SearchResultItem
                {
                    Title = name,
                    Subtitle = path.Contains('!') ? "Windows Store App" : path,
                    FullPath = path,
                    Type = SearchResultType.Application,
                    Score = 100
                });
            }
            catch
            {
                // Abaikan item yang gagal dibaca
            }
        }
    }

    public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (!_isInitialized)
        {
            RefreshCache();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return Task.FromResult<IReadOnlyList<SearchResultItem>>(_cachedApps.Take(maxResults).ToList());
        }

        var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = new List<SearchResultItem>();
        string fullQuery = query.Trim();

        lock (_lock)
        {
            foreach (var app in _cachedApps)
            {
                if (cancellationToken.IsCancellationRequested) break;

                string appTitle = app.Title.Trim();
                bool matchesSearch = false;
                int score = 0;

                // 1. Direct Term Match
                bool allTermsMatch = true;
                foreach (var term in terms)
                {
                    if (appTitle.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        allTermsMatch = false;
                        break;
                    }
                }

                if (allTermsMatch)
                {
                    matchesSearch = true;
                    if (appTitle.Equals(fullQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 120; // Exact app name match
                    }
                    else if (appTitle.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        score = 85;
                    }
                    else if (terms.Length > 0 && appTitle.StartsWith(terms[0], StringComparison.OrdinalIgnoreCase))
                    {
                        score = 70;
                    }
                    else
                    {
                        score = 45;
                    }
                }
                else
                {
                    // 2. Typo & Alias Tolerance (misal: "whatapps" -> "WhatsApp", "wa" -> "WhatsApp")
                    int fuzzyScore = CalculateFuzzyScore(fullQuery, appTitle);
                    if (fuzzyScore > 0)
                    {
                        matchesSearch = true;
                        score = fuzzyScore;
                    }
                }

                if (matchesSearch)
                {
                    // Penalti jika judul app terlalu panjang tapi hanya cocok sebagian kecil
                    score -= Math.Min(15, appTitle.Length / 5);

                    matches.Add(new SearchResultItem
                    {
                        Title = app.Title,
                        Subtitle = app.Subtitle,
                        FullPath = app.FullPath,
                        Type = SearchResultType.Application,
                        Score = score + UsageTracker.Instance.GetFrequencyBoost(app.FullPath)
                    });
                }
            }
        }

        var sorted = matches.OrderByDescending(m => m.Score).Take(maxResults).ToList();
        return Task.FromResult<IReadOnlyList<SearchResultItem>>(sorted);
    }

    /// <summary>
    /// Menghitung skor toleransi typo / singkatan umum (seperti whatapps, whatsapp, wa, tele, calc, chrome, dsb.)
    /// </summary>
    private static int CalculateFuzzyScore(string query, string title)
    {
        string q = query.ToLowerInvariant();
        string t = title.ToLowerInvariant();

        // Kasus khusus singkatan umum
        if (q == "wa" && t.StartsWith("whatsapp")) return 80;
        if (q == "tele" && t.StartsWith("telegram")) return 80;
        if (q == "calc" && t.StartsWith("calculator")) return 80;

        // Normalisasi huruf berulang (seperti "whatapps" vs "whatsapp")
        string normQ = NormalizeDoubleChars(q);
        string normT = NormalizeDoubleChars(t);
        if (normT.StartsWith(normQ) || normT.Contains(normQ))
        {
            return 65;
        }

        // Levenshtein distance sederhana jika query >= 4 karakter dan panjang mirip
        if (q.Length >= 4 && Math.Abs(q.Length - t.Length) <= 2)
        {
            int dist = ComputeLevenshtein(q, t);
            if (dist <= 2)
            {
                return 60 - (dist * 10);
            }
        }

        return 0;
    }

    private static string NormalizeDoubleChars(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new System.Text.StringBuilder();
        char prev = '\0';
        foreach (char c in input)
        {
            if (c != prev)
            {
                sb.Append(c);
                prev = c;
            }
        }
        return sb.ToString();
    }

    private static int ComputeLevenshtein(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        int[,] d = new int[n + 1, m + 1];

        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;

        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                int cost = (b[j - 1] == a[i - 1]) ? 0 : 1;
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + cost);
            }
        }
        return d[n, m];
    }
}
