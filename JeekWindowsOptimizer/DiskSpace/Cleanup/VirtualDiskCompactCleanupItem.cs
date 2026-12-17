using System.Runtime.InteropServices;
using System.Text;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public sealed class VirtualDiskCompactCleanupItem : DiskSpaceCleanupItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<VirtualDiskCompactCleanupItem>();

    public override string GroupNameKey => DeveloperCacheCleanupItem.DeveloperGroup;
    public override string NameKey => "VirtualDiskCompactCleanupName";
    public override string DescriptionKey => "VirtualDiskCompactCleanupDescription";
    protected override bool DefaultChecked => false;
    public override bool RequiresCaution => true;
    public override bool IsSlow => true;
    public override bool IsReclaimableUpperBound => true;
    public override string CleanupConfirmNote => Localizer.Get("VirtualDiskCompactConfirmNote");
    protected override bool IsDiscoveredAfterScan => _discovered;

    private readonly Func<IReadOnlyList<string>> _discoverVhdxs;
    private readonly Action _requireDockerStopped;
    private readonly Func<CancellationToken, Task> _shutdownWslAsync;
    private readonly Func<string, CancellationToken, Task> _runDiskpartScriptAsync;
    private readonly Func<string, long> _measureFile;
    private IReadOnlyList<string> _vhdxPaths = [];
    private bool _discovered;

    public VirtualDiskCompactCleanupItem()
        : this(
            DiscoverLiveSystemDriveVhdxs,
            WslStorage.RequireDockerStopped,
            token => CleanupCommand.Run("wsl.exe", "--shutdown", token),
            RunDiskpartScriptAsync,
            MeasureFileLength
        )
    { }

    internal VirtualDiskCompactCleanupItem(
        Func<IReadOnlyList<string>> discoverVhdxs,
        Action requireDockerStopped,
        Func<CancellationToken, Task> shutdownWslAsync,
        Func<string, CancellationToken, Task> runDiskpartScriptAsync,
        Func<string, long> measureFile
    )
    {
        _discoverVhdxs = discoverVhdxs;
        _requireDockerStopped = requireDockerStopped;
        _shutdownWslAsync = shutdownWslAsync;
        _runDiskpartScriptAsync = runDiskpartScriptAsync;
        _measureFile = measureFile;
        SetAvailable(false);
    }

    internal static IReadOnlyList<string> DiscoverLiveSystemDriveVhdxs()
    {
        List<WslDistribution> distros;
        try { distros = WslStorage.Discover(); }
        catch { distros = []; }

        string? dockerAnchor;
        try { dockerAnchor = DockerDiskStorage.Discover(); }
        catch { dockerAnchor = null; }

        return DiscoverSystemDriveVhdxs(
            distros,
            dockerAnchor,
            DockerDiskStorage.Resolve,
            File.Exists,
            DiskSpaceItemManager.IsOnSystemDrive
        );
    }

    internal static IReadOnlyList<string> DiscoverSystemDriveVhdxs(
        IEnumerable<WslDistribution> wslDistros,
        string? dockerAnchor,
        Func<string, string> resolveDockerAnchor,
        Func<string, bool> fileExists,
        Func<string, bool> isOnSystemDrive
    )
    {
        var candidates = new List<string>();
        foreach (var distro in wslDistros)
        {
            if (distro.Version != 2)
                continue;
            if (string.IsNullOrWhiteSpace(distro.Location) || string.IsNullOrWhiteSpace(distro.DiskName))
                continue;
            candidates.Add(Path.Join(distro.Location, distro.DiskName));
        }

        if (!string.IsNullOrWhiteSpace(dockerAnchor))
        {
            try
            {
                var resolved = resolveDockerAnchor(dockerAnchor);
                if (!string.IsNullOrWhiteSpace(resolved))
                    candidates.Add(Path.Join(resolved, DockerDiskStorage.DiskName));
            }
            catch
            {
                // Ignore broken Docker anchor during discovery.
            }
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in candidates)
        {
            string full;
            try { full = Path.GetFullPath(raw); }
            catch { continue; }

            if (!isOnSystemDrive(full) || !fileExists(full))
                continue;
            if (seen.Add(full))
                result.Add(full);
        }

        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    internal static string BuildCompactScript(string vhdxPath)
    {
        ValidateDiskpartPath(vhdxPath);
        return string.Join(
            "\r\n",
            $"select vdisk file=\"{vhdxPath}\"",
            "attach vdisk readonly",
            "compact vdisk",
            "detach vdisk"
        ) + "\r\n";
    }

    internal static string BuildDetachScript(string vhdxPath)
    {
        ValidateDiskpartPath(vhdxPath);
        return string.Join(
            "\r\n",
            $"select vdisk file=\"{vhdxPath}\"",
            "detach vdisk"
        ) + "\r\n";
    }

    private static void ValidateDiskpartPath(string vhdxPath)
    {
        if (string.IsNullOrWhiteSpace(vhdxPath)
            || vhdxPath.IndexOfAny(['"', '\r', '\n']) >= 0)
        {
            throw new ArgumentException("Invalid VHDX path for diskpart script.", nameof(vhdxPath));
        }
    }

    private static long MeasureFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private long MeasureAll(IReadOnlyList<string> paths)
    {
        long total = 0;
        foreach (var path in paths)
            total = checked(total + Math.Max(0, _measureFile(path)));
        return total;
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var discovered = _discoverVhdxs();
        _vhdxPaths = discovered;
        _discovered = discovered.Count > 0;
        return Task.FromResult(MeasureAll(discovered));
    }

    protected override Task<long> MeasureRemainingCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(MeasureAll(_vhdxPaths));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        var vhdxs = _vhdxPaths;
        if (vhdxs.Count == 0)
            return true;

        _requireDockerStopped();
        await _shutdownWslAsync(cancellationToken);

        CleanupProgress.BeginActiveCleaning();
        CleanupProgress.SetStepProgress(0, vhdxs.Count);

        var complete = true;
        for (var i = 0; i < vhdxs.Count; i++)
        {
            PauseGate.WaitCurrentIfPaused(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var vhdx = vhdxs[i];
            var detached = false;
            try
            {
                await _runDiskpartScriptAsync(BuildCompactScript(vhdx), cancellationToken);
                detached = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                complete = false;
                Log.ZLogWarning(ex, $"Failed to compact virtual disk {vhdx}");
            }
            finally
            {
                if (!detached)
                {
                    try
                    {
                        await _runDiskpartScriptAsync(BuildDetachScript(vhdx), CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log.ZLogWarning(ex, $"Best-effort detach failed for {vhdx}");
                    }
                }
            }

            CleanupProgress.SetStepProgress(i + 1, vhdxs.Count);
        }

        return complete;
    }

    private static async Task RunDiskpartScriptAsync(string scriptContent, CancellationToken cancellationToken)
    {
        var scriptPath = Path.Join(Path.GetTempPath(), $"jeek-diskpart-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllBytesAsync(scriptPath, EncodeForDiskpart(scriptContent), cancellationToken);
            await CleanupCommand.Run("diskpart.exe", $"/s \"{scriptPath}\"", cancellationToken);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { }
        }
    }

    private static byte[] EncodeForDiskpart(string text)
    {
        // diskpart /s rejects UTF-16 LE BOM; use system ANSI code page so non-ASCII paths work on localized Windows.
        var codePage = (uint)GetACP();
        if (codePage == 65001)
            return Encoding.UTF8.GetBytes(text);

        var byteCount = WideCharToMultiByte(codePage, 0, text, text.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
        if (byteCount <= 0)
            return Encoding.UTF8.GetBytes(text);

        var bytes = new byte[byteCount];
        var written = WideCharToMultiByte(codePage, 0, text, text.Length, bytes, byteCount, IntPtr.Zero, IntPtr.Zero);
        return written > 0 ? bytes : Encoding.UTF8.GetBytes(text);
    }

    [DllImport("kernel32.dll")]
    private static extern int GetACP();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WideCharToMultiByte(
        uint codePage,
        uint flags,
        string wideStr,
        int wideCharCount,
        byte[]? multiByteStr,
        int multiByteCount,
        IntPtr defaultChar,
        IntPtr usedDefaultChar
    );
}
