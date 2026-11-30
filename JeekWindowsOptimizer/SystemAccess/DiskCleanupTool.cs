using System.Runtime.InteropServices;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Invokes specific Windows Disk Cleanup (<c>VolumeCaches</c>) COM handlers directly
///     through <c>IEmptyVolumeCache2</c> / <c>IEmptyVolumeCache</c> on the system drive.
///     Avoids <c>cleanmgr.exe /sagerun</c>, which scans every registered handler across all
///     drives, falls back to <c>EVCF_ENABLEBYDEFAULT_AUTO</c> when <c>StateFlags</c> values
///     are absent (accidentally running unrelated handlers like Windows Error Reporting), and
///     leaves dual progress windows open on screen.
/// </summary>
public static class DiskCleanupTool
{
    private const string VolumeCachesKeyPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";

    private const int SOk = 0;
    private const int SFalse = 1;
    private const int EAbort = unchecked((int)0x80004004);

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DiskCleanupTool));

    /// <summary>Handlers that remove a previous Windows installation and its setup leftovers.</summary>
    public static readonly string[] PreviousInstallationHandlers =
    [
        "Previous Installations",
        "Temporary Setup Files",
        "Setup Log Files",
        "Windows Upgrade Log Files",
    ];

    public static bool HandlerExists(string handlerName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{VolumeCachesKeyPath}\{handlerName}");
        return key is not null;
    }

    /// <summary>Runs the requested VolumeCaches handlers on the system drive. Returns false when none exist or any fails.</summary>
    public static Task<bool> Run(
        IEnumerable<string> handlerNames,
        CancellationToken cancellationToken = default
    )
    {
        return RunOnVolume(
            handlerNames,
            DiskSpaceItemManager.SystemDriveRoot,
            purge: true,
            cancellationToken
        );
    }

    internal static Task<bool> RunOnVolume(
        IEnumerable<string> handlerNames,
        string volumeRoot,
        bool purge,
        CancellationToken cancellationToken = default
    )
    {
        var names = handlerNames.ToList();
        var normalizedVolume = NormalizeVolumeRoot(volumeRoot);
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(
                    RunRegisteredHandlers(names, normalizedVolume, purge, cancellationToken)
                );
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "DiskCleanupHandlers",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    private static string NormalizeVolumeRoot(string volumeRoot)
    {
        var trimmed = volumeRoot.Trim();
        if (trimmed.Length == 1)
            return trimmed + @":\";
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + @"\";
        return trimmed.EndsWith('\\') ? trimmed : trimmed + @"\";
    }

    private static bool RunRegisteredHandlers(
        IReadOnlyList<string> handlerNames,
        string volumeRoot,
        bool purge,
        CancellationToken cancellationToken
    )
    {
        var executedCount = 0;
        var allSucceeded = true;
        ulong completedHandlersFreed = 0;

        foreach (var name in handlerNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var handlerKey = Registry.LocalMachine.OpenSubKey(
                $@"{VolumeCachesKeyPath}\{name}",
                writable: false
            );
            if (handlerKey is null)
                continue;

            if (handlerKey.GetValue(null) is not string clsidText || !Guid.TryParse(clsidText, out var clsid))
            {
                Log.ZLogWarning($"Disk cleanup handler '{name}' has no valid CLSID.");
                continue;
            }

            var comType = Type.GetTypeFromCLSID(clsid);
            if (comType is null)
                continue;

            object? instance;
            try
            {
                instance = Activator.CreateInstance(comType);
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to create COM handler '{name}' ({clsid}).");
                executedCount++;
                allSucceeded = false;
                continue;
            }

            if (instance is null)
                continue;

            executedCount++;
            var refAdded = false;
            try
            {
                handlerKey.Handle.DangerousAddRef(ref refAdded);
                var ok = RunHandlerInstance(
                    instance,
                    handlerKey.Handle.DangerousGetHandle(),
                    volumeRoot,
                    name,
                    purge,
                    out var handlerSpaceUsed,
                    cancellationToken,
                    completedHandlersFreed
                );
                if (purge && handlerSpaceUsed > 0)
                    completedHandlersFreed += handlerSpaceUsed;
                if (!ok)
                    allSucceeded = false;
            }
            finally
            {
                if (refAdded)
                    handlerKey.Handle.DangerousRelease();
                if (Marshal.IsComObject(instance))
                    Marshal.FinalReleaseComObject(instance);
            }
        }

        return executedCount > 0 && allSucceeded;
    }

    internal static bool RunHandlerInstance(
        object instance,
        IntPtr hkRegKey,
        string volumeRoot,
        string handlerName,
        bool purge,
        out ulong spaceUsed,
        CancellationToken cancellationToken = default,
        ulong priorFreedBytes = 0
    )
    {
        spaceUsed = 0;
        cancellationToken.ThrowIfCancellationRequested();

        var displayName = IntPtr.Zero;
        var description = IntPtr.Zero;
        var btnText = IntPtr.Zero;
        uint flags = 0;
        int initHr;

        Func<IEmptyVolumeCacheCallBack, (int Hr, ulong Space)> getSpaceUsed;
        Func<ulong, IEmptyVolumeCacheCallBack, int> purgeFunc;
        Action deactivate;

        if (instance is IEmptyVolumeCache2 handler2)
        {
            initHr = handler2.InitializeEx(
                hkRegKey,
                volumeRoot,
                handlerName,
                ref displayName,
                ref description,
                ref btnText,
                ref flags
            );
            getSpaceUsed = cb =>
            {
                var hr = handler2.GetSpaceUsed(out var bytes, cb);
                return (hr, bytes);
            };
            purgeFunc = (bytes, cb) => handler2.Purge(bytes, cb);
            deactivate = () => handler2.Deactivate(out _);
        }
        else if (instance is IEmptyVolumeCache handler1)
        {
            initHr = handler1.Initialize(
                hkRegKey,
                volumeRoot,
                ref displayName,
                ref description,
                ref flags
            );
            getSpaceUsed = cb =>
            {
                var hr = handler1.GetSpaceUsed(out var bytes, cb);
                return (hr, bytes);
            };
            purgeFunc = (bytes, cb) => handler1.Purge(bytes, cb);
            deactivate = () => handler1.Deactivate(out _);
        }
        else
        {
            Log.ZLogWarning($"Disk cleanup handler '{handlerName}' does not implement IEmptyVolumeCache.");
            return false;
        }

        FreeCoTaskMem(displayName);
        FreeCoTaskMem(description);
        FreeCoTaskMem(btnText);

        // S_FALSE means this handler has no files to delete on the target volume;
        // cleanmgr treats it as a clean no-op without calling Deactivate.
        if (initHr == SFalse)
            return true;

        if (initHr < 0)
        {
            Log.ZLogWarning($"Disk cleanup handler '{handlerName}' Initialize failed: 0x{initHr:X8}");
            return false;
        }

        var callback = new ProgressCallback(cancellationToken, priorFreedBytes);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (scanHr, bytes) = getSpaceUsed(callback);
            if (scanHr == EAbort && cancellationToken.IsCancellationRequested)
                cancellationToken.ThrowIfCancellationRequested();
            if (scanHr < 0)
            {
                Log.ZLogWarning($"Disk cleanup handler '{handlerName}' GetSpaceUsed failed: 0x{scanHr:X8}");
                return false;
            }

            spaceUsed = bytes;
            if (!purge || bytes == 0)
                return true;

            cancellationToken.ThrowIfCancellationRequested();

            var purgeHr = purgeFunc(bytes, callback);
            if (purgeHr == EAbort && cancellationToken.IsCancellationRequested)
                cancellationToken.ThrowIfCancellationRequested();
            if (purgeHr < 0)
            {
                Log.ZLogWarning($"Disk cleanup handler '{handlerName}' Purge failed: 0x{purgeHr:X8}");
                return false;
            }

            return true;
        }
        finally
        {
            try
            {
                deactivate();
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Disk cleanup handler '{handlerName}' Deactivate threw.");
            }
        }
    }

    private static void FreeCoTaskMem(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            Marshal.FreeCoTaskMem(ptr);
    }

    private sealed class ProgressCallback(CancellationToken cancellationToken, ulong priorFreedBytes) : IEmptyVolumeCacheCallBack
    {
        public int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, string? pcwszStatus)
        {
            var scanned = ClampToInt64(priorFreedBytes + dwlSpaceUsed);
            if (scanned > 0)
                CleanupProgress.ReportPreparingBytes(scanned, "DiskSpacePreparingScan");
            return CheckProgress();
        }

        public int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags, string? pcwszStatus)
        {
            var processed = ClampToInt64(priorFreedBytes + dwlSpaceFreed);
            var total = ClampToInt64(priorFreedBytes + dwlSpaceToFree);
            if (processed > 0 || total > 0)
                CleanupProgress.SetByteProgress(processed, total);
            return CheckProgress();
        }

        private static long ClampToInt64(ulong value) =>
            value > long.MaxValue ? long.MaxValue : (long)value;

        private int CheckProgress()
        {
            if (cancellationToken.IsCancellationRequested)
                return EAbort;
            try
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return EAbort;
            }
            return cancellationToken.IsCancellationRequested ? EAbort : SOk;
        }
    }

    [ComImport]
    [Guid("6E793361-73C6-11D0-8469-00AA00442901")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEmptyVolumeCacheCallBack
    {
        [PreserveSig]
        int ScanProgress(
            ulong dwlSpaceUsed,
            uint dwFlags,
            [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus
        );

        [PreserveSig]
        int PurgeProgress(
            ulong dwlSpaceFreed,
            ulong dwlSpaceToFree,
            uint dwFlags,
            [MarshalAs(UnmanagedType.LPWStr)] string? pcwszStatus
        );
    }

    [ComImport]
    [Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEmptyVolumeCache
    {
        [PreserveSig]
        int Initialize(
            IntPtr hkRegKey,
            [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            ref IntPtr ppwszDisplayName,
            ref IntPtr ppwszDescription,
            ref uint pdwFlags
        );

        [PreserveSig]
        int GetSpaceUsed(out ulong pdwlSpaceUsed, IEmptyVolumeCacheCallBack? picb);

        [PreserveSig]
        int Purge(ulong dwlSpaceToFree, IEmptyVolumeCacheCallBack? picb);

        [PreserveSig]
        int ShowProperties(IntPtr hwnd);

        [PreserveSig]
        int Deactivate(out uint pdwFlags);
    }

    [ComImport]
    [Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IEmptyVolumeCache2
    {
        [PreserveSig]
        int Initialize(
            IntPtr hkRegKey,
            [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            ref IntPtr ppwszDisplayName,
            ref IntPtr ppwszDescription,
            ref uint pdwFlags
        );

        [PreserveSig]
        int GetSpaceUsed(out ulong pdwlSpaceUsed, IEmptyVolumeCacheCallBack? picb);

        [PreserveSig]
        int Purge(ulong dwlSpaceToFree, IEmptyVolumeCacheCallBack? picb);

        [PreserveSig]
        int ShowProperties(IntPtr hwnd);

        [PreserveSig]
        int Deactivate(out uint pdwFlags);

        [PreserveSig]
        int InitializeEx(
            IntPtr hkRegKey,
            [MarshalAs(UnmanagedType.LPWStr)] string pcwszVolume,
            [MarshalAs(UnmanagedType.LPWStr)] string pcwszKeyName,
            ref IntPtr ppwszDisplayName,
            ref IntPtr ppwszDescription,
            ref IntPtr ppwszBtnText,
            ref uint pdwFlags
        );
    }
}
