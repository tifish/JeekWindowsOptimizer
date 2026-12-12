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
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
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
    private const uint SHGFI_SMALLICON = 1;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x10;

    [DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags
    );

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(
        string szFileName,
        int nIconIndex,
        nint[] phiconLarge,
        nint[] phiconSmall,
        uint nIcons
    );

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(nint hIcon, out ICONINFO piconinfo);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetObject(nint hObject, int nCount, out BITMAP lpObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDIBits(
        nint hdc,
        nint hbm,
        uint start,
        uint cLines,
        byte[] lpvBits,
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

        var expandedIconPath = Environment.ExpandEnvironmentVariables(iconPath);
        var resolvedIconPath = ResolveIconPath(expandedIconPath);
        if (string.IsNullOrWhiteSpace(resolvedIconPath))
        {
            Log.ZLogWarning($"Failed to resolve tool icon path: {iconPath}");
            return null;
        }

        try
        {
            var png = TryParseIconResource(resolvedIconPath, out var filePath, out var index)
                ? EncodeIconResource(filePath, index) ?? EncodeShellIcon(filePath)
                : EncodeShellIcon(resolvedIconPath) ?? EncodeAssociatedIcon(resolvedIconPath);

            if (png is null)
                Log.ZLogWarning($"Failed to extract tool icon: {iconPath} -> {resolvedIconPath}");

            return png;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to extract tool icon: {iconPath} -> {resolvedIconPath}");
            return null;
        }
    }

    public static AvBitmap? TryLoadToolIcon(string iconPath)
    {
        var bytes = TryEncodeToolIconPng(iconPath);
        return bytes is null ? null : new AvBitmap(new MemoryStream(bytes));
    }

    private static string? ResolveIconPath(string iconPath)
    {
        if (TryParseIconResource(iconPath, out var resourceFilePath, out var index))
        {
            var resolvedResourceFilePath = ResolveIconFilePath(resourceFilePath);
            return resolvedResourceFilePath is null ? null : $"{resolvedResourceFilePath},{index}";
        }

        return ResolveIconFilePath(iconPath);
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

    private static byte[]? EncodeShellIcon(string fullPath)
    {
        if (!File.Exists(fullPath))
            return null;

        var shfi = new SHFILEINFO
        {
            szDisplayName = new string('\0', 260),
            szTypeName = new string('\0', 80),
        };

        _ = SHGetFileInfo(
            fullPath,
            0,
            ref shfi,
            (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_SMALLICON
        );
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

    private static byte[]? EncodeAssociatedIcon(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        if (string.IsNullOrEmpty(ext))
            return null;

        var shfi = new SHFILEINFO
        {
            szDisplayName = new string('\0', 260),
            szTypeName = new string('\0', 80),
        };

        _ = SHGetFileInfo(
            ext,
            0x80,
            ref shfi,
            (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES
        );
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
        if (!File.Exists(filePath))
            return null;

        var smallIcons = new nint[1];
        var largeIcons = new nint[1];

        _ = ExtractIconEx(filePath, index, largeIcons, smallIcons, 1);

        var iconHandle = smallIcons[0] != 0 ? smallIcons[0] : largeIcons[0];
        if (iconHandle == 0)
        {
            Log.ZLogWarning($"Icon resource not found: {filePath},{index}");
            return null;
        }

        try
        {
            return EncodeHIconToPng(iconHandle);
        }
        finally
        {
            foreach (var handle in smallIcons.Concat(largeIcons).Where(handle => handle != 0))
                DestroyIcon(handle);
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
