namespace QuickFind.SearchProviders.Documents;

/// <summary>Streams configured content roots without a filename-provider viewport limit.</summary>
public static class ContentCandidateEnumerator
{
    private static readonly HashSet<string> GeneratedDirectories = new(StringComparer.OrdinalIgnoreCase) {
        ".git", ".vs", "node_modules", "obj", ".verify-publish", ".repair-backups", ".frontend-backups", ".background-backups", "$RECYCLE.BIN", "System Volume Information"
    };
    private static readonly string OwnDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickFind", "Data");

    public static bool ShouldSkipPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (IsInsideOwnDataFolder(path)) return true;
        foreach (string part in path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (GeneratedDirectories.Contains(part)) return true;
        }
        return false;
    }

    private static bool IsInsideOwnDataFolder(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            return full.Equals(OwnDataFolder, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(OwnDataFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
    public static IEnumerable<string> Enumerate(IEnumerable<string> roots, IEnumerable<string> priorityFiles,
        CancellationToken token = default, Action<string, string>? reportError = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in priorityFiles)
        {
            token.ThrowIfCancellationRequested();
            if (DocumentTextExtractor.IsSupportedForContentSearch(file) && seen.Add(Path.GetFullPath(file)))
                yield return Path.GetFullPath(file);
        }
        // Stack.Pop mengambil item terakhir, jadi urutan dibalik agar folder pertama
        // yang dikonfigurasi (mis. Documents) tetap diperiksa lebih dulu.
        var pending = new Stack<string>(roots.Where(Directory.Exists).Select(Path.GetFullPath).Reverse());
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string folder = pending.Pop();
            if (!visited.Add(folder)) continue;
            if (GeneratedDirectories.Contains(Path.GetFileName(folder)) || folder.Equals(OwnDataFolder, StringComparison.OrdinalIgnoreCase)) continue;
            string[] files;
            try { files = Directory.GetFiles(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { reportError?.Invoke(folder, ex.Message); continue; }
            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                if (DocumentTextExtractor.IsSupportedForContentSearch(file) && seen.Add(file))
                    yield return file;
            }
            string[] children;
            try { children = Directory.GetDirectories(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { reportError?.Invoke(folder, ex.Message); continue; }
            foreach (string sub in children)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { reportError?.Invoke(sub, ex.Message); }
            }
        }
    }
}