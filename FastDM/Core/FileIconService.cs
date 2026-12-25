using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FastDM.Core;

/// <summary>
/// 通过 Windows Shell API (SHGetFileInfoW) 提取系统真实文件关联图标及可执行文件内嵌图标，
/// 结果统一 Freeze 并做内存缓存，零第三方依赖且避免 GDI 句柄泄漏。
/// </summary>
public static class FileIconService
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    private static readonly HashSet<string> PerFileIconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".ico", ".lnk", ".scr", ".cpl"
    };

    private static readonly ConcurrentDictionary<string, BitmapSource?> BitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte[]?> PngCache = new(StringComparer.OrdinalIgnoreCase);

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

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        out SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static string NormalizeExtension(string? fileNameOrExt)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrExt))
            return ".bin";

        var trimmed = fileNameOrExt.Trim();
        var ext = trimmed.StartsWith('.') && !trimmed.Contains('\\') && !trimmed.Contains('/')
            ? trimmed
            : Path.GetExtension(trimmed);

        if (string.IsNullOrWhiteSpace(ext) || ext == ".")
            return ".bin";

        return ext.ToLowerInvariant();
    }

    public static ImageSource? GetIcon(string? fileName, string? fullPath = null) =>
        GetBitmapSource(fileName, fullPath);

    public static BitmapSource? GetBitmapSource(string? fileName, string? fullPath = null)
    {
        var (cacheKey, targetPath, useAttributes) = ResolveLookup(fileName, fullPath);
        return BitmapCache.GetOrAdd(cacheKey, _ => ExtractBitmap(targetPath, useAttributes));
    }

    public static byte[]? GetIconPngBytes(string? fileName, string? fullPath = null)
    {
        var (cacheKey, targetPath, useAttributes) = ResolveLookup(fileName, fullPath);
        return PngCache.GetOrAdd(cacheKey, _ =>
        {
            var bmp = BitmapCache.GetOrAdd(cacheKey, _ => ExtractBitmap(targetPath, useAttributes));
            if (bmp is null)
                return null;

            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        });
    }

    private static (string CacheKey, string TargetPath, bool UseFileAttributes) ResolveLookup(string? fileName, string? fullPath)
    {
        var ext = NormalizeExtension(string.IsNullOrWhiteSpace(fileName) ? fullPath : fileName);
        if (!string.IsNullOrWhiteSpace(fullPath) &&
            PerFileIconExtensions.Contains(ext) &&
            File.Exists(fullPath))
        {
            return ($"file:{fullPath}", fullPath, false);
        }

        return ($"ext:{ext}", "fastdm_placeholder" + ext, true);
    }

    private static BitmapSource? ExtractBitmap(string pathOrDummy, bool useFileAttributes)
    {
        uint flags = SHGFI_ICON | SHGFI_SMALLICON;
        uint attrs = 0;
        if (useFileAttributes)
        {
            flags |= SHGFI_USEFILEATTRIBUTES;
            attrs = FILE_ATTRIBUTE_NORMAL;
        }

        var shinfo = new SHFILEINFO();
        try
        {
            var res = SHGetFileInfo(
                pathOrDummy,
                attrs,
                out shinfo,
                (uint)Marshal.SizeOf<SHFILEINFO>(),
                flags);

            if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
                return null;

            var bmp = Imaging.CreateBitmapSourceFromHIcon(
                shinfo.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shinfo.hIcon != IntPtr.Zero)
                DestroyIcon(shinfo.hIcon);
        }
    }
}
