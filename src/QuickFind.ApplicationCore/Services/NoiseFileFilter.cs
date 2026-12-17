using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace QuickFind.ApplicationCore.Services;

/// <summary>
/// Mengenali file/folder "sampah" yang tidak pernah dibuka pengguna: cache browser & aplikasi,
/// folder temp, folder build/dependency, dan file sementara Office. Dipakai untuk menyembunyikan
/// hasil seperti itu dari daftar pencarian, kecuali pengguna sedang mencari kata tersebut
/// (mis. mengetik "cache" atau "node_modules").
/// </summary>
public static class NoiseFileFilter
{
    private static readonly HashSet<string> NoiseDirectorySegments = new(StringComparer.OrdinalIgnoreCase)
    {
        // Version control & dependency / build output
        ".git", ".svn", ".hg", "node_modules", "__pycache__", ".venv", "venv",
        "obj", "bin", "dist", "build", ".vs", ".vscode", ".idea",
        ".pytest_cache", ".mypy_cache", ".ruff_cache", ".next", ".nuxt",
        ".parcel-cache", ".turbo", ".vite", ".gradle", ".m2", ".npm", ".nuget",
        ".yarn", ".pnpm-store", ".cargo", ".rustup", ".dotnet",

        // Cache aplikasi & browser
        ".cache", "cache", "caches", "cache_data", "code cache", "gpu cache",
        "gpucache", "service worker", "cachestorage", "inetcache",
        "temporary internet files", "webcache", "indexeddb", "leveldb",
        "session storage", "local storage", "blob_storage", "shared_proto_db",

        // Temp & daur ulang
        "temp", "tmp", "$recycle.bin", "system volume information",

        // Folder sistem Windows yang isinya bukan dokumen pengguna
        "winsxs", "installer", "servicing", "softwaredistribution", "prefetch",
        "driverstore", "filerepository"
    };

    private static readonly HashSet<string> NoiseFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "thumbs.db", "ehthumbs.db", "desktop.ini", ".ds_store", "iconcache.db",
        "ntuser.dat", "ntuser.ini"
    };

    private static readonly string[] NoiseNamePrefixes =
    {
        "~$",          // lock file Office (Word/Excel/PowerPoint)
        "~wrl",        // file sementara Word
        "thumbcache_", // cache thumbnail Explorer
        "iconcache_"
    };

    private static readonly string[] NoiseFileExtensions =
    {
        ".tmp", ".temp", ".cache", ".bak", ".old", ".part", ".partial",
        ".crdownload", ".lock", ".pyc", ".pyo", ".db-shm", ".db-wal",
        ".etl", ".pf", ".dmp", ".tlog"
    };

    /// <summary>Path yang selalu dianggap data internal aplikasi.</summary>
    private static readonly string[] NoisePathFragments =
    {
        @"\appdata\local\packages\",
        @"\microsoft\windows\notifications\"
    };

    /// <summary>Kata yang, bila diketik pengguna, mematikan filter noise untuk query itu.</summary>
    private static readonly string[] StandDownKeywords =
    {
        "cache", "caches", "inetcache", "gpucache", "thumbcache", "temp", "temporary",
        "tmp", "appdata", "recycle", "node_modules", "nuget", "npm", "gradle",
        "winsxs", "installer", "prefetch", "indexeddb", "leveldb", "cachestorage",
        "obj", "bin", "dist", "build", "packages"
    };

    public static bool IsNoise(string? fullPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        string normalized = fullPath.Replace('/', '\\');
        string trimmed = normalized.TrimEnd('\\');
        string fileName = Path.GetFileName(trimmed);

        if (!string.IsNullOrEmpty(fileName))
        {
            if (NoiseFileNames.Contains(fileName)) return true;
            foreach (string prefix in NoiseNamePrefixes)
            {
                if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (!isDirectory)
            {
                foreach (string ext in NoiseFileExtensions)
                {
                    if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
        }

        string lower = normalized.ToLowerInvariant();
        foreach (string fragment in NoisePathFragments)
        {
            if (lower.Contains(fragment)) return true;
        }

        string[] segments = trimmed.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int directoryCount = isDirectory ? segments.Length : segments.Length - 1;
        for (int i = 0; i < directoryCount; i++)
        {
            if (NoiseDirectorySegments.Contains(segments[i])) return true;
        }

        return false;
    }

    /// <summary>True bila query menyebut nama folder/kata noise, mis. "cache" atau "node_modules".</summary>
    public static bool QueryMentionsNoise(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery)) return false;

        string[] tokens = rawQuery.Split(new[] { ' ', '\t', '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
        {
            string low = token.Trim('"').ToLowerInvariant();
            foreach (string keyword in StandDownKeywords)
            {
                if (low.Equals(keyword, StringComparison.OrdinalIgnoreCase)) return true;
                if (keyword.Length >= 4 && low.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }
}
