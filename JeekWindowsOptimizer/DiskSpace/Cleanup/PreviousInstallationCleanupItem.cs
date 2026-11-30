using System.Runtime.InteropServices;
using Jeek.Avalonia.Localization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace JeekWindowsOptimizer;

/// <summary>
///     Windows.old and the hidden upgrade staging folders. User-accessible files and
///     empty subdirectories are deleted bottom-up first for immediate progress and
///     responsive pause/stop (leaving $WINDOWS.~BT, reparse points, hardlinked
///     read-only files, and TrustedInstaller entries untouched), then finalized
///     through Disk Cleanup's own handlers so ownership and pending-rollback
///     bookkeeping are handled by Windows.
///     Windows only offers "go back to the previous version" for a limited number of
///     days and then deletes the folder itself, so the row starts checked once that
///     window has passed (or when only staging leftovers remain) and stays unchecked
///     while a rollback is still possible.
/// </summary>
public class PreviousInstallationCleanupItem : DiskSpaceCleanupItem
{
    /// <summary>Windows' own default; DISM /Set-OSUninstallWindow writes the override read below.</summary>
    private const int DefaultUninstallWindowDays = 10;

    private static readonly EnumerationOptions TopLevelAllEntriesOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
    };

    private readonly Func<IReadOnlyList<string>> _pathsProvider;
    private readonly Func<IReadOnlyList<string>, CancellationToken, long> _measurePaths;
    private readonly Func<ulong, ulong, CancellationToken, Task<bool>> _directPurge;
    private readonly Func<CancellationToken, Task<bool>> _fallbackClean;
    private readonly bool _enableFastPreClean;

    public PreviousInstallationCleanupItem()
        : this(
            () => Paths,
            MeasurePathsWithMftOrFallback,
            (remainingBytes, priorFreedBytes, ct) => DiskCleanupTool.RunDirectPurgeAsync(
                DiskCleanupTool.PreviousInstallationHandlers,
                DiskCleanupTool.DirectPurgePreviousInstallationHandlers,
                remainingBytes,
                ct,
                priorFreedBytes
            ),
            ct => DiskCleanupTool.Run(DiskCleanupTool.PreviousInstallationHandlers, ct),
            enableFastPreClean: true
        )
    { }

    internal PreviousInstallationCleanupItem(
        Func<IReadOnlyList<string>> pathsProvider,
        Func<IReadOnlyList<string>, CancellationToken, long> measurePaths,
        Func<ulong, ulong, CancellationToken, Task<bool>> directPurge,
        Func<CancellationToken, Task<bool>> fallbackClean,
        bool enableFastPreClean = false
    )
    {
        _pathsProvider = pathsProvider;
        _measurePaths = measurePaths;
        _directPurge = directPurge;
        _fallbackClean = fallbackClean;
        _enableFastPreClean = enableFastPreClean;
    }

    internal int MeasureRemainingCalls { get; private set; }

    public override string NameKey => "PreviousInstallationCleanupName";
    public override string DescriptionKey => "PreviousInstallationCleanupDescription";

    protected override bool DefaultChecked => false;
    public override bool IsSlow => true;
    protected override bool TracksFreedBytesDuringClean => true;

    protected override bool? AutoCheckAfterScan => !IsRollbackAvailable;

    public bool IsRollbackAvailable { get; private set; }
    public int UninstallWindowDays { get; private set; } = DefaultUninstallWindowDays;
    public int RollbackDaysLeft { get; private set; }

    public static string WindowsOldPath => Path.Join(DiskSpaceItemManager.SystemDriveRoot, "Windows.old");

    public static IReadOnlyList<string> Paths
    {
        get
        {
            var root = DiskSpaceItemManager.SystemDriveRoot;
            return
            [
                WindowsOldPath,
                Path.Join(root, "$Windows.~BT"),
                Path.Join(root, "$Windows.~WS"),
                Path.Join(root, "$GetCurrent"),
            ];
        }
    }

    private static long MeasurePathsWithMftOrFallback(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (NtfsMftScanner.TryGetDirectoriesSizeFromActiveScope(paths, out var scopedSize, excludeExternalHardlinks: true))
            return scopedSize;

        var snapshot = NtfsMftScanner.TryScanVolume(DiskSpaceItemManager.SystemDriveRoot, cancellationToken);
        if (snapshot is not null && snapshot.TryGetDirectoriesSize(paths, out var mftSize, excludeExternalHardlinks: true))
            return mftSize;

        return paths.Sum(path => FileSystemCleaner.GetDirectorySize(path, cancellationToken));
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        UpdateRollbackState();
        var paths = _pathsProvider();
        if (paths.All(path => !Directory.Exists(path)))
            return Task.FromResult(0L);

        return Task.FromResult(_measurePaths(paths, cancellationToken));
    }

    protected override Task<long> MeasureRemainingCore(CancellationToken cancellationToken)
    {
        MeasureRemainingCalls++;
        UpdateRollbackState();
        var paths = _pathsProvider();
        if (paths.All(path => !Directory.Exists(path)))
            return Task.FromResult(0L);

        return Task.FromResult(_measurePaths(paths, cancellationToken));
    }

    private void UpdateRollbackState()
    {
        UninstallWindowDays = ReadUninstallWindowDays();
        RollbackDaysLeft = 0;
        IsRollbackAvailable = false;

        if (!Directory.Exists(WindowsOldPath))
            return;

        try
        {
            var age = DateTime.Now - Directory.GetCreationTime(WindowsOldPath);
            var daysLeft = UninstallWindowDays - (int)age.TotalDays;
            if (daysLeft <= 0)
                return;

            RollbackDaysLeft = daysLeft;
            IsRollbackAvailable = true;
        }
        catch
        {
            // Unreadable timestamp: assume the rollback still works and stay unchecked.
            IsRollbackAvailable = true;
        }
    }

    private static int ReadUninstallWindowDays()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Setup\Uninstall");
            if (key?.GetValue("UninstallWindow") is int days && days > 0)
                return days;
        }
        catch
        {
            // Key is absent on a machine that never upgraded; the default applies.
        }

        return DefaultUninstallWindowDays;
    }

    protected override string BuildStatusText()
    {
        if (State == DiskSpaceItemState.Scanned && ReclaimableBytes > 0)
        {
            return IsRollbackAvailable
                ? string.Format(Localizer.Get("PreviousInstallationRollbackAvailable"), RollbackDaysLeft)
                : Localizer.Get("PreviousInstallationRollbackExpired");
        }

        return base.BuildStatusText();
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        var paths = _pathsProvider();
        if (paths.All(path => !Directory.Exists(path)))
            return true;

        var knownTotal = SizeBytes is > 0 and var knownBytes ? (ulong)knownBytes : 0UL;
        ulong preFreed = 0;

        if (_enableFastPreClean)
        {
            foreach (var path in paths)
            {
                var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(Path.GetFileName(trimmed), "$WINDOWS.~BT", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!Directory.Exists(path) || !FileSystemCleaner.IsPlainDirectoryPath(path))
                    continue;
                var (pathFreed, _) = PreCleanDirectoryContents(new DirectoryInfo(path), isRoot: true, cancellationToken);
                preFreed += (ulong)Math.Max(0, pathFreed);
            }
        }

        if (knownTotal > 0)
        {
            var remaining = preFreed >= knownTotal ? 1UL : knownTotal - preFreed;
            return await _directPurge(remaining, preFreed, cancellationToken);
        }

        return await _fallbackClean(cancellationToken);
    }

    /// <summary>
    ///     Deletes user-accessible files and empty subdirectories bottom-up with immediate
    ///     progress and responsive pause/stop. Preserves <c>$WINDOWS.~BT</c> (needed by
    ///     <c>setupcln.dll</c> for <c>RemoveUninstall</c>), reparse points, hardlinked
    ///     read-only files, and protected system entries for <c>setupcln.dll</c> to finalize.
    /// </summary>
    internal static (long FreedBytes, bool AllChildrenRemoved) PreCleanDirectoryContents(
        DirectoryInfo directory,
        bool isRoot,
        CancellationToken cancellationToken
    )
    {
        long freed = 0;
        var allChildrenRemoved = true;
        try
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", TopLevelAllEntriesOptions))
            {
                PauseGate.WaitCurrentIfPaused(cancellationToken);
                if (isRoot && entry is DirectoryInfo
                    && string.Equals(entry.Name, "$WINDOWS.~BT", StringComparison.OrdinalIgnoreCase))
                {
                    allChildrenRemoved = false;
                    continue;
                }

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    allChildrenRemoved = false;
                    continue;
                }

                switch (entry)
                {
                    case DirectoryInfo dir:
                        var (childFreed, childEmpty) = PreCleanDirectoryContents(dir, isRoot: false, cancellationToken);
                        freed += childFreed;
                        if (childEmpty)
                        {
                            PauseGate.WaitCurrentIfPaused(cancellationToken);
                            if (!TryDeleteEmptyDirectory(dir))
                                allChildrenRemoved = false;
                        }
                        else
                        {
                            allChildrenRemoved = false;
                        }
                        break;
                    case FileInfo file:
                        if (TryDeleteSafeFile(file, out var fileFreed))
                            freed += fileFreed;
                        else
                            allChildrenRemoved = false;
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Inaccessible directory (e.g. TrustedInstaller ACL) — left for setupcln.dll.
            allChildrenRemoved = false;
        }

        return (freed, allChildrenRemoved);
    }

    private static bool TryDeleteEmptyDirectory(DirectoryInfo dir)
    {
        try
        {
            var attrs = dir.Attributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return false;
            if ((attrs & FileAttributes.ReadOnly) != 0)
                dir.Attributes = attrs & ~FileAttributes.ReadOnly;
            dir.Delete(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteSafeFile(FileInfo file, out long freedBytes)
    {
        freedBytes = 0;
        try
        {
            var attrs = file.Attributes;
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return false;

            var length = file.Length;
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                // Never strip ReadOnly on hardlinked files (e.g. Windows.old\Windows\WinSxS
                // hardlinked into live C:\Windows\WinSxS); leave them for setupcln.dll.
                if (!HasSingleHardlink(file.FullName))
                    return false;
                file.Attributes = attrs & ~FileAttributes.ReadOnly;
            }

            file.Delete();
            CleanupProgress.ReportBytesDelta(length, length, 1);
            freedBytes = length;
            return true;
        }
        catch
        {
            // Protected (TrustedInstaller) or locked — leave for setupcln.dll without counting progress.
            return false;
        }
    }

    private static bool HasSingleHardlink(string path)
    {
        try
        {
            using var handle = CreateFileW(
                path,
                dwDesiredAccess: 0, // FILE_READ_ATTRIBUTES / metadata query only
                dwShareMode: 7,     // READ | WRITE | DELETE
                IntPtr.Zero,
                dwCreationDisposition: 3, // OPEN_EXISTING
                dwFlagsAndAttributes: 0x02000000, // FILE_FLAG_BACKUP_SEMANTICS
                IntPtr.Zero
            );
            if (handle.IsInvalid)
                return false;
            return GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks <= 1;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation
    );
}
