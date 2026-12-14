using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace QuickFind.ApplicationCore.Services;

public sealed class DuplicateFileGroup
{
    public required string Hash { get; init; }
    public required long FileSize { get; init; }
    public required IReadOnlyList<string> FilePaths { get; init; }
    public long WastedBytes => FileSize * Math.Max(0, FilePaths.Count - 1);
    public string Summary => $"{FilePaths.Count} salinan • {FormatBytes(FileSize)} / file • Hemat {FormatBytes(WastedBytes)}";

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.##} GB";
    }
}

/// <summary>
/// 3-stage duplicate file finder (Size -> 4 KiB head+tail partial hash -> full SHA-256)
/// inspired by SearchMyFiles and FastFind.
/// </summary>
public static class DuplicateFinderService
{
    private const int PartialChunkBytes = 4096;

    public static Task<IReadOnlyList<DuplicateFileGroup>> FindDuplicatesAsync(
        IEnumerable<string> roots,
        long minSizeBytes = 1,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<DuplicateFileGroup>>(() =>
        {
            var validRoots = roots
                .Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
                .Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (validRoots.Count == 0) return Array.Empty<DuplicateFileGroup>();

            // Stage 1: Group by exact file size
            progress?.Report("Tahap 1/3: Mengelompokkan ukuran file…");
            var bySize = new Dictionary<long, List<string>>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
            };

            foreach (string root in validRoots)
            {
                foreach (string file in Directory.EnumerateFiles(root, "*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!seenPaths.Add(file)) continue;
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.Length < minSizeBytes) continue;
                        if (!bySize.TryGetValue(info.Length, out var list))
                        {
                            list = new List<string>();
                            bySize[info.Length] = list;
                        }
                        list.Add(info.FullName);
                    }
                    catch { }
                }
            }

            var sizeCandidates = bySize.Where(kv => kv.Value.Count > 1).ToList();
            if (sizeCandidates.Count == 0) return Array.Empty<DuplicateFileGroup>();

            // Stage 2: Partial hash (first 4 KiB + last 4 KiB)
            progress?.Report($"Tahap 2/3: Memeriksa sidik jari parsial ({sizeCandidates.Count} grup ukuran)…");
            var partialGroups = new List<(long Size, List<string> Paths)>();
            foreach (var (size, paths) in sizeCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var byPartial = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        string partial = ComputePartialHash(path, size);
                        if (!byPartial.TryGetValue(partial, out var list))
                        {
                            list = new List<string>();
                            byPartial[partial] = list;
                        }
                        list.Add(path);
                    }
                    catch { }
                }

                foreach (var list in byPartial.Values.Where(l => l.Count > 1))
                    partialGroups.Add((size, list));
            }

            if (partialGroups.Count == 0) return Array.Empty<DuplicateFileGroup>();

            // Stage 3: Full SHA-256 verification
            progress?.Report($"Tahap 3/3: Verifikasi SHA-256 penuh ({partialGroups.Count} kandidat)…");
            var results = new List<DuplicateFileGroup>();
            foreach (var (size, paths) in partialGroups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var byFullHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        string hash = ComputeFullSha256(path);
                        if (!byFullHash.TryGetValue(hash, out var list))
                        {
                            list = new List<string>();
                            byFullHash[hash] = list;
                        }
                        list.Add(path);
                    }
                    catch { }
                }

                foreach (var (hash, dupPaths) in byFullHash.Where(kv => kv.Value.Count > 1))
                {
                    results.Add(new DuplicateFileGroup
                    {
                        Hash = hash,
                        FileSize = size,
                        FilePaths = dupPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
                    });
                }
            }

            return results.OrderByDescending(g => g.WastedBytes).ToList();
        }, cancellationToken);

    private static string ComputePartialHash(string path, long fileSize)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        byte[] buffer = new byte[PartialChunkBytes];

        int headRead = fs.Read(buffer, 0, (int)Math.Min(PartialChunkBytes, fileSize));
        sha.TransformBlock(buffer, 0, headRead, null, 0);

        if (fileSize > PartialChunkBytes)
        {
            long tailOffset = Math.Max(headRead, fileSize - PartialChunkBytes);
            fs.Seek(tailOffset, SeekOrigin.Begin);
            int tailRead = fs.Read(buffer, 0, (int)Math.Min(PartialChunkBytes, fileSize - tailOffset));
            sha.TransformBlock(buffer, 0, tailRead, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private static string ComputeFullSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
