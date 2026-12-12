using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

public static partial class DiskCleanupTool
{
    private const uint ClsctxInprocServer = 0x1;
    private static readonly Guid IidIEmptyVolumeCache = new("8FCE5227-04DA-11d1-A004-00805F8ABE06");
    private static readonly Guid IidIEmptyVolumeCache2 = new("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    private static object? CreateVolumeCacheComInstance(Guid clsid)
    {
        if (CoCreateInstance(clsid, 0, ClsctxInprocServer, IidIEmptyVolumeCache2, out var ptr2) >= 0 && ptr2 != 0)
        {
            try
            {
                return ComWrappers.GetOrCreateObjectForComInstance(ptr2, CreateObjectFlags.UniqueInstance);
            }
            finally
            {
                Marshal.Release(ptr2);
            }
        }

        if (CoCreateInstance(clsid, 0, ClsctxInprocServer, IidIEmptyVolumeCache, out var ptr1) >= 0 && ptr1 != 0)
        {
            try
            {
                return ComWrappers.GetOrCreateObjectForComInstance(ptr1, CreateObjectFlags.UniqueInstance);
            }
            finally
            {
                Marshal.Release(ptr1);
            }
        }

        return null;
    }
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

    /// <summary>
    ///     Handlers implemented by <c>setupcln.dll</c> whose <c>Purge(dwlSpaceToFree, picb)</c>
    ///     does not depend on prior <c>GetSpaceUsed</c> state, so resuming after cancellation
    ///     can pass the remaining byte count directly without re-scanning.
    /// </summary>
    public static readonly string[] DirectPurgePreviousInstallationHandlers =
    [
        "Previous Installations",
    ];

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

    /// <summary>
    ///     Purges using a previously known remaining byte count, skipping <c>GetSpaceUsed</c>
    ///     for handlers in <paramref name="directPurgeHandlers" /> so resuming after a cancelled
    ///     run starts deleting immediately without scanning the directory tree again.
    /// </summary>
    public static Task<bool> RunDirectPurgeAsync(
        IEnumerable<string> handlerNames,
        IEnumerable<string> directPurgeHandlers,
        ulong knownSpaceBytes,
        CancellationToken cancellationToken = default,
        ulong initialPriorFreedBytes = 0
    )
    {
        var specs = handlerNames.Select(name => new HandlerSpec(name, null)).ToList();
        return RunDirectPurgeCoreAsync(
            specs,
            directPurgeHandlers,
            knownSpaceBytes,
            initialPriorFreedBytes,
            NormalizeVolumeRoot(DiskSpaceItemManager.SystemDriveRoot),
            cancellationToken
        );
    }

    internal static Task<bool> RunDirectPurgeFromFactoriesAsync(
        IEnumerable<(string Name, Func<object?> CreateInstance)> handlers,
        IEnumerable<string> directPurgeHandlers,
        ulong knownSpaceBytes,
        string volumeRoot,
        CancellationToken cancellationToken = default,
        ulong initialPriorFreedBytes = 0
    )
    {
        var specs = handlers.Select(h => new HandlerSpec(h.Name, h.CreateInstance)).ToList();
        return RunDirectPurgeCoreAsync(
            specs,
            directPurgeHandlers,
            knownSpaceBytes,
            initialPriorFreedBytes,
            NormalizeVolumeRoot(volumeRoot),
            cancellationToken
        );
    }

    private static Task<bool> RunDirectPurgeCoreAsync(
        IReadOnlyList<HandlerSpec> specs,
        IEnumerable<string> directPurgeHandlers,
        ulong knownSpaceBytes,
        ulong initialPriorFreedBytes,
        string normalizedVolume,
        CancellationToken cancellationToken
    )
    {
        var directSet = new HashSet<string>(directPurgeHandlers, StringComparer.OrdinalIgnoreCase);
        var progress = CleanupProgress.Current;
        var pauseGate = PauseGate.Current;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var thread = new Thread(() =>
        {
            var executedCount = 0;
            var allSucceeded = true;
            ulong completedHandlersFreed = initialPriorFreedBytes;
            try
            {
                foreach (var spec in specs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!TryOpenHandler(spec, out var key, out var instance, ref executedCount, ref allSucceeded))
                        continue;

                    var refAdded = false;
                    var initSucceeded = false;
                    Action? deactivate = null;
                    try
                    {
                        var hkRegKey = IntPtr.Zero;
                        if (key is not null)
                        {
                            key.Handle.DangerousAddRef(ref refAdded);
                            hkRegKey = key.Handle.DangerousGetHandle();
                        }

                        if (!TryBindAndInitialize(
                                instance!,
                                hkRegKey,
                                normalizedVolume,
                                spec.Name,
                                out var initHr,
                                out var getSpaceUsed,
                                out var purgeFunc,
                                out deactivate))
                        {
                            allSucceeded = false;
                            continue;
                        }

                        if (initHr == SFalse)
                            continue;
                        if (initHr < 0)
                        {
                            allSucceeded = false;
                            continue;
                        }

                        initSucceeded = true;
                        cancellationToken.ThrowIfCancellationRequested();

                        ulong bytesToPurge;
                        ulong expectedTotal;
                        if (knownSpaceBytes > 0 && directSet.Contains(spec.Name))
                        {
                            bytesToPurge = knownSpaceBytes;
                            expectedTotal = Math.Max(knownSpaceBytes, completedHandlersFreed + knownSpaceBytes);
                        }
                        else
                        {
                            var scanCb = new ProgressCallback(
                                cancellationToken,
                                completedHandlersFreed,
                                expectedTotalBytes: knownSpaceBytes,
                                progress,
                                pauseGate
                            );
                            var (scanHr, scannedBytes) = getSpaceUsed!(scanCb);
                            if (cancellationToken.IsCancellationRequested)
                                cancellationToken.ThrowIfCancellationRequested();
                            if (scanHr < 0)
                            {
                                Log.ZLogWarning($"Disk cleanup handler '{spec.Name}' GetSpaceUsed failed: 0x{scanHr:X8}");
                                allSucceeded = false;
                                continue;
                            }
                            if (scannedBytes == 0)
                                continue;
                            bytesToPurge = scannedBytes;
                            expectedTotal = Math.Max(knownSpaceBytes, completedHandlersFreed + scannedBytes);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        var purgeCb = new ProgressCallback(
                            cancellationToken,
                            completedHandlersFreed,
                            expectedTotal,
                            progress,
                            pauseGate
                        );
                        var purgeHr = purgeFunc!(bytesToPurge, purgeCb);
                        if (cancellationToken.IsCancellationRequested)
                            cancellationToken.ThrowIfCancellationRequested();
                        if (purgeHr < 0)
                        {
                            Log.ZLogWarning($"Disk cleanup handler '{spec.Name}' Purge failed: 0x{purgeHr:X8}");
                            allSucceeded = false;
                        }
                        else
                        {
                            completedHandlersFreed += bytesToPurge;
                        }
                    }
                    finally
                    {
                        if (initSucceeded && deactivate is not null)
                        {
                            try { deactivate(); }
                            catch (Exception ex) { Log.ZLogWarning(ex, $"Disk cleanup handler '{spec.Name}' Deactivate threw."); }
                        }
                        if (refAdded && key is not null)
                            key.Handle.DangerousRelease();
                        key?.Dispose();
                    }
                }

                completion.TrySetResult(executedCount > 0 && allSucceeded);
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
            Name = "DiskCleanupDirectPurge",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    private readonly record struct HandlerSpec(string Name, Func<object?>? CustomFactory);

    private static bool TryOpenHandler(
        HandlerSpec spec,
        out RegistryKey? handlerKey,
        out object? instance,
        ref int executedCount,
        ref bool allSucceeded
    )
    {
        handlerKey = null;
        instance = null;

        if (spec.CustomFactory is not null)
        {
            try
            {
                instance = spec.CustomFactory();
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to create handler '{spec.Name}'.");
                executedCount++;
                allSucceeded = false;
                return false;
            }

            if (instance is null)
                return false;

            executedCount++;
            return true;
        }

        handlerKey = Registry.LocalMachine.OpenSubKey(
            $@"{VolumeCachesKeyPath}\{spec.Name}",
            writable: false
        );
        if (handlerKey is null)
            return false;

        if (handlerKey.GetValue(null) is not string clsidText || !Guid.TryParse(clsidText, out var clsid))
        {
            Log.ZLogWarning($"Disk cleanup handler '{spec.Name}' has no valid CLSID.");
            handlerKey.Dispose();
            handlerKey = null;
            return false;
        }

        try
        {
            instance = CreateVolumeCacheComInstance(clsid);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to create COM handler '{spec.Name}' ({clsid}).");
            handlerKey.Dispose();
            handlerKey = null;
            executedCount++;
            allSucceeded = false;
            return false;
        }

        if (instance is null)
        {
            handlerKey.Dispose();
            handlerKey = null;
            return false;
        }

        executedCount++;
        return true;
    }

    private static bool TryBindAndInitialize(
        object instance,
        IntPtr hkRegKey,
        string volumeRoot,
        string handlerName,
        out int initHr,
        out Func<IEmptyVolumeCacheCallBack, (int Hr, ulong Space)>? getSpaceUsed,
        out Func<ulong, IEmptyVolumeCacheCallBack, int>? purgeFunc,
        out Action? deactivate
    )
    {
        var displayName = IntPtr.Zero;
        var description = IntPtr.Zero;
        var btnText = IntPtr.Zero;
        uint flags = 0;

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
            initHr = 0;
            getSpaceUsed = null;
            purgeFunc = null;
            deactivate = null;
            return false;
        }

        FreeCoTaskMem(displayName);
        FreeCoTaskMem(description);
        FreeCoTaskMem(btnText);

        if (initHr < 0)
            Log.ZLogWarning($"Disk cleanup handler '{handlerName}' Initialize failed: 0x{initHr:X8}");

        return true;
    }

    internal static long ClampToInt64(ulong value) =>
        value > long.MaxValue ? long.MaxValue : (long)value;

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

            object? instance;
            try
            {
                instance = CreateVolumeCacheComInstance(clsid);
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
            if (cancellationToken.IsCancellationRequested)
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
            if (cancellationToken.IsCancellationRequested)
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

    [GeneratedComClass]
    private sealed partial class ProgressCallback(
        CancellationToken cancellationToken,
        ulong priorBytes,
        ulong expectedTotalBytes = 0,
        CleanupProgressTracker? progress = null,
        PauseGate? pauseGate = null
    ) : IEmptyVolumeCacheCallBack
    {
        public int ScanProgress(ulong dwlSpaceUsed, uint dwFlags, string? pcwszStatus)
        {
            var tracker = progress ?? CleanupProgress.Current;
            if (tracker is not null)
            {
                var scanned = ClampToInt64(priorBytes + dwlSpaceUsed);
                if (scanned > 0)
                {
                    tracker.SetMeasuredBytes(scanned);
                    tracker.ReportPreparingBytes(scanned, "DiskSpacePreparingScan");
                }
            }
            return CheckProgress();
        }

        public int PurgeProgress(ulong dwlSpaceFreed, ulong dwlSpaceToFree, uint dwFlags, string? pcwszStatus)
        {
            var processed = ClampToInt64(priorBytes + dwlSpaceFreed);
            var total = ClampToInt64(Math.Max(expectedTotalBytes, priorBytes + dwlSpaceToFree));
            if (processed > 0 || total > 0)
            {
                var tracker = progress ?? CleanupProgress.Current;
                tracker?.SetByteProgress(processed, total);
            }
            return CheckProgress();
        }

        private int CheckProgress()
        {
            if (cancellationToken.IsCancellationRequested)
                return EAbort;
            var gate = pauseGate ?? PauseGate.Current;
            if (gate is { IsPaused: true })
            {
                try
                {
                    gate.WaitIfPaused(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return EAbort;
                }
            }
            return cancellationToken.IsCancellationRequested ? EAbort : SOk;
        }
    }

    [GeneratedComInterface]
    [Guid("6E793361-73C6-11D0-8469-00AA00442901")]
    internal partial interface IEmptyVolumeCacheCallBack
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

    [GeneratedComInterface]
    [Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06")]
    internal partial interface IEmptyVolumeCache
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

    [GeneratedComInterface]
    [Guid("02b7e3ba-4db3-11d2-b2d9-00c04f8eec8c")]
    internal partial interface IEmptyVolumeCache2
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
