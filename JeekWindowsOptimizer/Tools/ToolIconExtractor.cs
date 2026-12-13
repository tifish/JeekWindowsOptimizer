using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using JeekTools;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using ZLogger;
using AvBitmap = Avalonia.Media.Imaging.Bitmap;

namespace JeekWindowsOptimizer;

[SupportedOSPlatform("windows")]
internal static partial class ToolIconExtractor
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ToolIconExtractor));
    private static readonly Lock PathCacheLock = new();
    private static string? _cachedPathValue;
    private static string[] _cachedPathDirs = [];

    [GeneratedRegex(@"^(?<path>.+),(?<index>-?\d+)$")]
    private static partial Regex IconResourceRegex();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;

        public fixed char szDisplayName[260];
        public fixed char szTypeName[80];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x10;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        out SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags
    );

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconEx(
        string szFileName,
        int nIconIndex,
        out nint phiconLarge,
        out nint phiconSmall,
        uint nIcons
    );

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW", ExactSpelling = true, SetLastError = true)]
    private static extern int GetObject(nint hObject, int nCount, out BITMAP lpObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        [Out] byte[] lpvBits,
        ref BITMAPINFOHEADER lpbmi,
        uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    internal static byte[]? TryEncodeToolIconPng(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath))
            return null;

        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(iconPath);
            var explicitResource = TryParseIconResource(expanded, out var filePath, out var index);
            var resolved = ResolveIconFilePath(filePath);
            if (resolved is null)
            {
                Log.ZLogWarning($"Failed to resolve tool icon path: {iconPath}");
                return null;
            }

            // The shell can return the generic application icon even when the EXE has its own.
            var extension = Path.GetExtension(resolved);
            byte[]? png = null;
            if (
                explicitResource
                || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".cpl", StringComparison.OrdinalIgnoreCase)
            )
                png = EncodeIconResource(resolved, index);

            png ??= EncodeShellIcon(resolved, extension);
            if (png is null && extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
                png = EncodeIconResource(Path.Join(Environment.SystemDirectory, "cmd.exe"), 0);

            if (png is null)
                Log.ZLogWarning($"Failed to extract tool icon: {iconPath} -> {resolved}");

            return png;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to extract tool icon: {iconPath}");
            return null;
        }
    }

    public static AvBitmap? TryLoadToolIcon(string iconPath)
    {
        var bytes = TryEncodeToolIconPng(iconPath);
        return bytes is null ? null : new AvBitmap(new MemoryStream(bytes));
    }

    private static string? ResolveIconFilePath(string filePath)
    {
        if (File.Exists(filePath))
            return filePath;

        if (Path.IsPathRooted(filePath))
            return null;

        var systemPath = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var systemFilePath = Path.Join(systemPath, filePath);
        if (File.Exists(systemFilePath))
            return systemFilePath;

        foreach (var directory in GetPathDirectories())
        {
            try
            {
                var pathFilePath = Path.Join(directory, filePath);
                if (File.Exists(pathFilePath))
                    return pathFilePath;
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
        }

        return null;
    }

    private static string[] GetPathDirectories()
    {
        var raw = Environment.GetEnvironmentVariable("PATH") ?? "";
        lock (PathCacheLock)
        {
            if (string.Equals(_cachedPathValue, raw, StringComparison.Ordinal))
                return _cachedPathDirs;

            _cachedPathValue = raw;
            _cachedPathDirs = raw.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
            return _cachedPathDirs;
        }
    }

    private static bool TryParseIconResource(string iconPath, out string filePath, out int index)
    {
        var match = IconResourceRegex().Match(iconPath);
        if (match.Success)
        {
            filePath = match.Groups["path"].Value.Trim().Trim('"');
            index = int.Parse(match.Groups["index"].Value);
            return true;
        }

        filePath = iconPath;
        index = 0;
        return false;
    }

    private static byte[]? EncodeShellIcon(string fullPath, string extension)
    {
        // SHGetFileInfo requires COM on the calling thread, including thread pool workers.
        var initHr = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
        try
        {
            var png = EncodeShellIcon(fullPath, 0, SHGFI_ICON);
            if (png is null && extension.Length > 0)
                png = EncodeShellIcon(extension, FILE_ATTRIBUTE_NORMAL, SHGFI_ICON | SHGFI_USEFILEATTRIBUTES);
            return png;
        }
        finally
        {
            if (initHr is 0 or 1)
                CoUninitialize();
        }
    }

    private static byte[]? EncodeShellIcon(string path, uint attributes, uint flags)
    {
        _ = SHGetFileInfo(path, attributes, out var shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
        if (shfi.hIcon == 0)
            return null;

        try
        {
            return EncodeHIconToPng(shfi.hIcon);
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }

    private static byte[]? EncodeIconResource(string filePath, int index)
    {
        _ = ExtractIconEx(filePath, index, out var large, out var small, 1);
        var iconHandle = large != 0 ? large : small;
        if (iconHandle == 0)
            return null;

        try
        {
            return EncodeHIconToPng(iconHandle);
        }
        finally
        {
            if (large != 0)
                DestroyIcon(large);
            if (small != 0 && small != large)
                DestroyIcon(small);
        }
    }

    private static unsafe byte[]? EncodeHIconToPng(nint hIcon)
    {
        if (!GetIconInfo(hIcon, out var iconInfo))
            return null;

        try
        {
            var hBitmap = iconInfo.hbmColor != 0 ? iconInfo.hbmColor : iconInfo.hbmMask;
            if (hBitmap == 0)
                return null;

            if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out var bmp) == 0)
                return null;

            var width = bmp.bmWidth;
            var height = iconInfo.hbmColor != 0 ? bmp.bmHeight : bmp.bmHeight / 2;
            if (width <= 0 || height <= 0)
                return null;

            var pixels = new byte[width * height * 4];
            var bmi = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down BGRA
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0, // BI_RGB
            };

            var hdc = GetDC(0);
            try
            {
                if (GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, 0) == 0)
                    return null;

                // If the color bitmap has no alpha channel (all zeros), derive alpha from the mask bitmap.
                var hasAlpha = false;
                for (var i = 3; i < pixels.Length; i += 4)
                {
                    if (pixels[i] != 0)
                    {
                        hasAlpha = true;
                        break;
                    }
                }

                if (!hasAlpha && iconInfo.hbmMask != 0)
                {
                    var maskPixels = new byte[width * height * 4];
                    var maskBmi = bmi;
                    if (GetDIBits(hdc, iconInfo.hbmMask, 0, (uint)height, maskPixels, ref maskBmi, 0) != 0)
                    {
                        for (var i = 0; i < pixels.Length; i += 4)
                            pixels[i + 3] = maskPixels[i] == 0 ? (byte)255 : (byte)0;
                    }
                    else
                    {
                        for (var i = 3; i < pixels.Length; i += 4)
                            pixels[i] = 255;
                    }
                }
            }
            finally
            {
                ReleaseDC(0, hdc);
            }

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            using var skBitmap = new SKBitmap(info);
            fixed (byte* src = pixels)
            {
                Buffer.MemoryCopy(src, (void*)skBitmap.GetPixels(), pixels.Length, pixels.Length);
            }
            using var image = SKImage.FromBitmap(skBitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            return data?.ToArray();
        }
        finally
        {
            if (iconInfo.hbmColor != 0)
                DeleteObject(iconInfo.hbmColor);
            if (iconInfo.hbmMask != 0)
                DeleteObject(iconInfo.hbmMask);
        }
    }
}
