using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Allowlisted application, shader, and Electron/AI-editor cache directories on the system drive.
///     Never follows reparse points and skips in-use files without failing the cleanup item.
/// </summary>
internal sealed class AppCachePaths
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(AppCachePaths));

    internal static readonly string[] Kinds =
    [
        "ShaderCache",
        "RdpCache",
        "SteamCache",
        "EpicGamesCache",
        "WeChatCache",
        "DiscordCache",
        "SpotifyCache",
        "ElectronAiEditors",
    ];

    private static readonly EnumerationOptions TopLevelNonReparseOptions =
        new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

    internal string Local { get; }
    internal string Roaming { get; }

    internal AppCachePaths()
        : this(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        )
    { }

    internal AppCachePaths(string local, string roaming)
    {
        Local = local;
        Roaming = roaming;
    }

    internal IReadOnlyList<string> Resolve(string kind) => kind switch
    {
        "ShaderCache" =>
        [
            Path.Join(Local, "D3DSCache"),
            Path.Join(Local, "NVIDIA", "DXCache"),
            Path.Join(Local, "NVIDIA", "GLCache"),
            Path.Join(Local, "AMD", "DxCache"),
            Path.Join(Local, "AMD", "GLCache"),
            Path.Join(Local, "Intel", "ShaderCache"),
        ],
        "RdpCache" =>
        [
            Path.Join(Local, "Microsoft", "Terminal Server Client", "Cache"),
        ],
        "SteamCache" =>
        [
            Path.Join(Local, "Steam", "htmlcache"),
        ],
        "EpicGamesCache" => ResolveEpicGamesCaches(),
        "WeChatCache" =>
        [
            Path.Join(Roaming, "Tencent", "xwechat", "update"),
            Path.Join(Roaming, "Tencent", "xwechat", "log"),
            Path.Join(Roaming, "Tencent", "xwechat", "crashinfo"),
            Path.Join(Roaming, "Tencent", "WeChat", "log"),
        ],
        "DiscordCache" => new[] { "discord", "discordptb", "discordcanary" }
            .SelectMany(product => new[] { "Cache", "Code Cache", "GPUCache" }
                .Select(cache => Path.Join(Roaming, product, cache)))
            .ToArray(),
        "SpotifyCache" =>
        [
            Path.Join(Local, "Spotify", "Data"),
            Path.Join(Local, "Spotify", "Browser", "Cache"),
        ],
        "ElectronAiEditors" => new[] { "Cursor", "Windsurf", "Trae", "t3code", "t3code-v2" }
            .SelectMany(product => new[] { "Cache", "Code Cache", "CachedData", "GPUCache", "GrShaderCache" }
                .Select(cache => Path.Join(Roaming, product, cache)))
            .ToArray(),
        _ => throw new ArgumentException("Unknown app cache kind: " + kind, nameof(kind)),
    };

    private string[] ResolveEpicGamesCaches()
    {
        var paths = new List<string>
        {
            Path.Join(Local, "com.epicgames.eglv2", "cache"),
            Path.Join(Local, "com.epicgames.eglv2", "EBWebView", "Default", "Cache"),
            Path.Join(Local, "com.epicgames.eglv2", "EBWebView", "Default", "Code Cache"),
            Path.Join(Local, "com.epicgames.eglv2", "EBWebView", "Default", "GPUCache"),
            Path.Join(Local, "com.epicgames.eglv2", "EBWebView", "GrShaderCache"),
        };

        var legacySaved = Path.Join(Local, "EpicGamesLauncher", "Saved");
        if (Directory.Exists(legacySaved) && FileSystemCleaner.IsPlainDirectoryPath(legacySaved))
        {
            try
            {
                foreach (var dir in new DirectoryInfo(legacySaved).EnumerateDirectories("webcache*", TopLevelNonReparseOptions))
                    paths.Add(dir.FullName);
            }
            catch
            {
                // Ignore inaccessible legacy Epic directory.
            }
        }

        return paths.ToArray();
    }

    internal string[] ResolveExistingAccessible(string kind) =>
        Resolve(kind)
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))
            .Where(p => DiskSpaceItemManager.IsOnSystemDrive(p) && Directory.Exists(p) && FileSystemCleaner.IsPlainDirectoryPath(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    internal long Measure(string kind, CancellationToken cancellationToken, out IReadOnlyList<string> existingPaths)
    {
        var paths = ResolveExistingAccessible(kind);
        existingPaths = paths;
        long total = 0;
        foreach (var path in paths)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            total = checked(total + FileSystemCleaner.GetDirectorySize(path, cancellationToken));
        }
        return total;
    }

    internal void Clean(string kind, CancellationToken cancellationToken)
    {
        var paths = ResolveExistingAccessible(kind);
        var skippedDirs = 0;
        foreach (var path in paths)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            FileSystemCleaner.DeleteDirectoryContents(path, cancellationToken);
            try
            {
                if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                    skippedDirs++;
            }
            catch
            {
                skippedDirs++;
            }
        }

        if (skippedDirs > 0)
            Log.ZLogInformation($"App cache cleanup '{kind}' left in-use entries in {skippedDirs} directory(ies).");
    }
}
