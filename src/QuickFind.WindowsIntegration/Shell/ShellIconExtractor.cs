using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickFind.WindowsIntegration.Shell;

public static class ShellIconExtractor
{
    private static readonly ConcurrentDictionary<string, ImageSource> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHGetFileInfoW")]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;

    public static Task<ImageSource?> GetIconAsync(string fullPath, bool isDirectory)
    {
        return Task.Run<ImageSource?>(() =>
        {
            try
            {
                // Jika ini adalah Windows Store / UWP Application (AUMID)
                if (fullPath.Contains('!') && !File.Exists(fullPath) && !Directory.Exists(fullPath))
                {
                    string uwpCacheKey = ":uwp:" + fullPath;
                    if (_iconCache.TryGetValue(uwpCacheKey, out var uwpIcon))
                    {
                        return uwpIcon;
                    }

                    // 1. Coba ekstrak icon langsung dari package manifest/assets WindowsApps
                    var uwpExtracted = TryExtractUwpIcon(fullPath);
                    if (uwpExtracted != null)
                    {
                        _iconCache[uwpCacheKey] = uwpExtracted;
                        return uwpExtracted;
                    }

                    // 2. Fallback icon aplikasi untuk UWP
                    SHFILEINFO uwpInfo = new SHFILEINFO();
                    uint uwpFlags = SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES;
                    IntPtr uwpRes = SHGetFileInfo("dummy.exe", 0x00000080u, ref uwpInfo, (uint)Marshal.SizeOf(uwpInfo), uwpFlags);
                    if (uwpRes != IntPtr.Zero && uwpInfo.hIcon != IntPtr.Zero)
                    {
                        try
                        {
                            var bs = Imaging.CreateBitmapSourceFromHIcon(uwpInfo.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            bs.Freeze();
                            _iconCache[uwpCacheKey] = bs;
                            return bs;
                        }
                        finally
                        {
                            DestroyIcon(uwpInfo.hIcon);
                        }
                    }
                    return null;
                }

                string ext = Path.GetExtension(fullPath);
                bool hasPerFileIcon = isDirectory
                    || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".ico", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".msc", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".cpl", StringComparison.OrdinalIgnoreCase);

                // Untuk folder (bisa punya custom icon), shortcut, exe, ico, url, dll., gunakan path lengkap sebagai cache key
                string cacheKey = hasPerFileIcon ? fullPath : ext;
                if (string.IsNullOrEmpty(cacheKey)) cacheKey = ":unknown:";

                if (_iconCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }

                SHFILEINFO shinfo = new SHFILEINFO();
                uint flags = SHGFI_ICON | SHGFI_LARGEICON;
                string lookupPath;

                // Jika file nyata ada di disk, prioritaskan ambil icon asli langsung dari path-nya
                if (File.Exists(fullPath))
                {
                    lookupPath = fullPath;
                }
                else if (isDirectory && Directory.Exists(fullPath))
                {
                    lookupPath = fullPath;
                }
                else
                {
                    // Fallback USEFILEATTRIBUTES untuk dummy file
                    uint attributes = isDirectory ? 0x00000010u : 0x00000080u;
                    flags |= SHGFI_USEFILEATTRIBUTES;
                    lookupPath = isDirectory ? "dummy_folder" : ("dummy" + (cacheKey == ":unknown:" ? ".exe" : cacheKey));
                    IntPtr dummyRes = SHGetFileInfo(lookupPath, attributes, ref shinfo, (uint)Marshal.SizeOf(shinfo), flags);
                    if (dummyRes != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
                    {
                        try
                        {
                            var bs = Imaging.CreateBitmapSourceFromHIcon(shinfo.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            bs.Freeze();
                            _iconCache[cacheKey] = bs;
                            return bs;
                        }
                        finally
                        {
                            DestroyIcon(shinfo.hIcon);
                        }
                    }
                    return null;
                }

                IntPtr res = SHGetFileInfo(lookupPath, 0, ref shinfo, (uint)Marshal.SizeOf(shinfo), flags);
                if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
                {
                    try
                    {
                        var bs = Imaging.CreateBitmapSourceFromHIcon(shinfo.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                        bs.Freeze();
                        _iconCache[cacheKey] = bs;
                        return bs;
                    }
                    finally
                    {
                        DestroyIcon(shinfo.hIcon);
                    }
                }
            }
            catch
            {
            }
            return null;
        });
    }

    private static ImageSource? TryExtractUwpIcon(string aumid)
    {
        try
        {
            int bangIdx = aumid.IndexOf('!');
            string packageFamily = bangIdx > 0 ? aumid.Substring(0, bangIdx) : aumid;

            string[] searchKeys = new[]
            {
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages",
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\PackageRepository\Packages"
            };

            var roots = new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine };
            foreach (var regRoot in roots)
            {
                foreach (var subPath in searchKeys)
                {
                    using var key = regRoot.OpenSubKey(subPath);
                    if (key == null) continue;

                    string[] pkgNames = key.GetSubKeyNames();
                    foreach (var pkgName in pkgNames)
                    {
                        bool match = pkgName.StartsWith(packageFamily, StringComparison.OrdinalIgnoreCase);
                        if (!match && packageFamily.Contains('_'))
                        {
                            string prefix = packageFamily.Substring(0, packageFamily.IndexOf('_'));
                            match = pkgName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                        }

                        if (match)
                        {
                            using var pkgKey = key.OpenSubKey(pkgName);
                            if (pkgKey != null)
                            {
                                string? rootFolder = pkgKey.GetValue("PackageRootFolder") as string;
                                if (string.IsNullOrEmpty(rootFolder))
                                {
                                    rootFolder = pkgKey.GetValue("Path") as string;
                                }

                                if (!string.IsNullOrEmpty(rootFolder) && Directory.Exists(rootFolder))
                                {
                                    string? iconPath = FindBestIconInPackageFolder(rootFolder);
                                    if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
                                    {
                                        byte[] bytes = File.ReadAllBytes(iconPath);
                                        using var ms = new MemoryStream(bytes);
                                        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                                        if (decoder.Frames.Count > 0)
                                        {
                                            var frame = decoder.Frames[0];
                                            frame.Freeze();
                                            return frame;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static string? FindBestIconInPackageFolder(string rootFolder)
    {
        try
        {
            string assetsDir = Path.Combine(rootFolder, "Assets");
            if (!Directory.Exists(assetsDir)) assetsDir = rootFolder;

            string[] files = Directory.GetFiles(assetsDir, "*.png", SearchOption.AllDirectories);
            string? best = null;
            int bestScore = -1;

            foreach (var f in files)
            {
                string name = Path.GetFileName(f).ToLowerInvariant();
                int score = 0;
                if (name.Contains("applist")) score += 100;
                if (name.Contains("logo")) score += 50;
                if (name.Contains("targetsize-48") || name.Contains("targetsize-44")) score += 80;
                else if (name.Contains("targetsize-32")) score += 70;
                else if (name.Contains("targetsize-256")) score += 60;
                else if (name.Contains("scale-200") || name.Contains("scale-100")) score += 40;
                if (name.Contains("lightunplated") || name.Contains("unplated")) score += 10;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = f;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }
}
