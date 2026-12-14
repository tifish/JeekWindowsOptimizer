using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JeekTools;
using Microsoft.Win32.SafeHandles;

namespace JeekWindowsOptimizer;

/// <summary>
///     High-throughput native Win32 file enumeration, deletion, and migration engine.
///     Uses <c>\\?\</c> extended-length paths, 64 KiB <c>FindFirstFileExW(FindExInfoBasic | FIND_FIRST_EX_LARGE_FETCH)</c>,
///     POSIX read-only-ignoring disposition deletes, drive-adaptive parallelism (SSD vs HDD),
///     size-stratified copying (thread-local buffers for small files, 4 MiB double-buffered
///     pipelined I/O with NTFS pre-allocation for large files), and handle-based <c>SetFileTime</c>.
/// </summary>
internal static class FastFileOperations
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;

    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;

    private const uint CreateNew = 1;
    private const uint CreateAlways = 2;
    private const uint OpenExisting = 3;

    private const uint FileAttributeReadOnly = 0x00000001;
    private const uint FileAttributeHidden = 0x00000002;
    private const uint FileAttributeSystem = 0x00000004;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeArchive = 0x00000020;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeRecallOnOpen = 0x00040000;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;

    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const uint FindFirstExLargeFetch = 0x00000002;

    private const int FileEndOfFileInfoClass = 6;
    private const int FileDispositionInfoExClass = 21;

    private const uint FileDispositionDelete = 0x00000001;
    private const uint FileDispositionPosixSemantics = 0x00000002;
    private const uint FileDispositionIgnoreReadonlyAttribute = 0x00000010;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorDirNotEmpty = 145;

    private const int FileBatchSize = 64;
    private const int SmallFileBufferBytes = 512 * 1024;
    private const int LargeFileThresholdBytes = 2 * 1024 * 1024;
    private const int LargeFileBufferBytes = 4 * 1024 * 1024;
    private const int PreallocateThresholdBytes = 64 * 1024;

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private static readonly ConcurrentDictionary<string, bool?> DriveIsSsdCache = new(StringComparer.OrdinalIgnoreCase);

    internal static string ToExtendedPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\"))
            return path;

        var full = Path.GetFullPath(path);
        if (full.Length > 3)
            full = Path.TrimEndingDirectorySeparator(full);

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    internal static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
            return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path[4..];
        return path;
    }

    internal static string JoinChild(string extendedDir, string childName)
    {
        if (extendedDir.EndsWith('\\'))
            return extendedDir + childName;
        return string.Concat(extendedDir, "\\", childName);
    }

    internal static bool? TryIsDriveSsd(string path)
    {
        try
        {
            var normalized = StripExtendedPrefix(path);
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return null;

            return DriveIsSsdCache.GetOrAdd(root, static r =>
            {
                try
                {
                    var drive = new DriveInfo(r);
                    return drive.TryIsSSD(out var isSsd) ? isSsd : null;
                }
                catch
                {
                    return null;
                }
            });
        }
        catch
        {
            return null;
        }
    }

    internal static int GetDeleteConcurrency(string path)
    {
        var isSsd = TryIsDriveSsd(path);
        if (isSsd == false)
            return 2;
        return Math.Clamp(Environment.ProcessorCount, 8, 16);
    }

    internal static (int SmallWorkers, int LargeWorkers) GetCopyConcurrency(string sourcePath, string targetPath)
    {
        var srcSsd = TryIsDriveSsd(sourcePath);
        var dstSsd = TryIsDriveSsd(targetPath);
        if (srcSsd == false || dstSsd == false)
            return (2, 1);

        var small = Math.Clamp(Environment.ProcessorCount, 6, 12);
        var large = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        return (small, large);
    }

    internal static int GetScanConcurrency(string path)
    {
        var isSsd = TryIsDriveSsd(path);
        if (isSsd == false)
            return 2;
        return Math.Clamp(Environment.ProcessorCount, 4, 12);
    }

    /// <summary>
    ///     Deletes a file using native Win32 APIs without throwing managed exceptions.
    ///     For read-only files, uses <c>FILE_DISPOSITION_INFO_EX</c> (POSIX + ignore read-only)
    ///     so no separate <c>SetFileAttributesW</c> round-trip is needed.
    /// </summary>
    internal static bool TryDeleteFileFast(
        string extendedPath,
        uint knownAttributes,
        out int win32Error,
        bool preserveReadOnlyHardlinks = false
    )
    {
        if ((knownAttributes & FileAttributeReadOnly) != 0)
        {
            if (preserveReadOnlyHardlinks && !HasSingleHardlink(extendedPath))
            {
                win32Error = ErrorAccessDenied;
                return false;
            }
            if (TryDeleteWithDispositionEx(extendedPath, out win32Error))
                return true;
            if (win32Error is ErrorFileNotFound or ErrorPathNotFound)
                return true;

            // Fallback for filesystems/OS that reject FILE_DISPOSITION_INFO_EX.
            SetFileAttributesW(extendedPath, FileAttributeNormal);
            if (DeleteFileW(extendedPath))
            {
                win32Error = 0;
                return true;
            }
            win32Error = Marshal.GetLastWin32Error();
            return win32Error is ErrorFileNotFound or ErrorPathNotFound;
        }

        if (DeleteFileW(extendedPath))
        {
            win32Error = 0;
            return true;
        }

        win32Error = Marshal.GetLastWin32Error();
        if (win32Error is ErrorFileNotFound or ErrorPathNotFound)
        {
            win32Error = 0;
            return true;
        }

        if (win32Error == ErrorAccessDenied)
        {
            var attrs = GetFileAttributesW(extendedPath);
            if (attrs != uint.MaxValue && (attrs & FileAttributeReadOnly) != 0)
            {
                // Directory-entry attributes from FindFirstFileExW can lag behind MFT attributes
                // when ReadOnly was set via a sibling hardlink; re-check link count before deleting.
                if (preserveReadOnlyHardlinks && !HasSingleHardlink(extendedPath))
                    return false;
                if (TryDeleteWithDispositionEx(extendedPath, out win32Error))
                    return true;
                SetFileAttributesW(extendedPath, FileAttributeNormal);
                if (DeleteFileW(extendedPath))
                {
                    win32Error = 0;
                    return true;
                }
                win32Error = Marshal.GetLastWin32Error();
                return win32Error is ErrorFileNotFound or ErrorPathNotFound;
            }
        }

        return false;
    }

    private static unsafe bool TryDeleteWithDispositionEx(string extendedPath, out int win32Error)
    {
        using var handle = CreateFileW(
            extendedPath,
            DeleteAccess,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            return win32Error is ErrorFileNotFound or ErrorPathNotFound;
        }

        uint flags = FileDispositionDelete | FileDispositionPosixSemantics | FileDispositionIgnoreReadonlyAttribute;
        if (SetFileInformationByHandle(handle, FileDispositionInfoExClass, &flags, sizeof(uint)))
        {
            win32Error = 0;
            return true;
        }

        win32Error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>
    ///     Atomically removes an empty directory via <c>RemoveDirectoryW</c> without pre-enumerating it.
    /// </summary>
    internal static bool TryDeleteEmptyDirectoryFast(string extendedPath, uint knownAttributes, out int win32Error)
    {
        if (RemoveDirectoryW(extendedPath))
        {
            win32Error = 0;
            return true;
        }

        win32Error = Marshal.GetLastWin32Error();
        if (win32Error is ErrorFileNotFound or ErrorPathNotFound)
        {
            win32Error = 0;
            return true;
        }

        if (win32Error == ErrorAccessDenied)
        {
            var attrs = knownAttributes != 0 ? knownAttributes : GetFileAttributesW(extendedPath);
            if (attrs != uint.MaxValue && (attrs & FileAttributeReadOnly) != 0)
            {
                SetFileAttributesW(extendedPath, attrs & ~FileAttributeReadOnly);
                if (RemoveDirectoryW(extendedPath))
                {
                    win32Error = 0;
                    return true;
                }
                win32Error = Marshal.GetLastWin32Error();
                return win32Error is ErrorFileNotFound or ErrorPathNotFound;
            }
        }

        return false;
    }

    internal static bool HasSingleHardlink(string extendedPath)
    {
        using var handle = CreateFileW(
            extendedPath,
            0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero
        );
        if (handle.IsInvalid)
            return false;
        return GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks <= 1;
    }

    private readonly record struct DirNode(string ExtendedPath, int Depth, uint Attributes);
    private readonly record struct FileDeleteNode(string ExtendedPath, long Length, uint Attributes);

    private readonly struct DeleteWorkItem
    {
        public readonly string? DirPath;
        public readonly int DirDepth;
        public readonly FileDeleteNode[]? FileBatch;
        public readonly int FileCount;

        public DeleteWorkItem(string dirPath, int dirDepth)
        {
            DirPath = dirPath;
            DirDepth = dirDepth;
            FileBatch = null;
            FileCount = 0;
        }

        public DeleteWorkItem(FileDeleteNode[] batch, int count)
        {
            DirPath = null;
            DirDepth = 0;
            FileBatch = batch;
            FileCount = count;
        }
    }

    /// <summary>
    ///     Deletes the contents of <paramref name="directoryPath" /> in parallel across both deep trees
    ///     and large flat directories, then removes empty subdirectories bottom-up by depth.
    ///     Caller must have already validated <paramref name="directoryPath" /> is a plain directory.
    /// </summary>
    internal static long DeleteDirectoryContentsParallel(
        string directoryPath,
        bool removeLinks,
        CancellationToken cancellationToken,
        bool previousInstallSafeMode = false
    )
    {
        var rootExt = ToExtendedPath(directoryPath);
        var concurrency = GetDeleteConcurrency(directoryPath);
        var pauseGate = PauseGate.Current;
        var progress = CleanupProgress.Current;

        var workStack = new ConcurrentStack<DeleteWorkItem>();
        var dirsByDepth = new ConcurrentBag<DirNode>();
        using var workAvailable = new SemaphoreSlim(0);
        var activeWork = 1; // Root directory
        workStack.Push(new DeleteWorkItem(rootExt, 0));
        workAvailable.Release();

        long totalFreed = 0;
        var cancelled = 0;

        void EnqueueWork(DeleteWorkItem item)
        {
            Interlocked.Increment(ref activeWork);
            workStack.Push(item);
            workAvailable.Release();
        }

        void CompleteWork()
        {
            if (Interlocked.Decrement(ref activeWork) == 0)
                workAvailable.Release(concurrency);
        }

        void DeleteFileBatch(
            FileDeleteNode[] batch,
            int count,
            ref long localFreedTotal,
            ref long pendingProcessed,
            ref long pendingFreed,
            ref int pendingFiles,
            ref long lastFlushTick
        )
        {
            for (var i = 0; i < count; i++)
            {
                if ((i & 31) == 0)
                    CheckPauseOrCancel(pauseGate, cancellationToken);

                var item = batch[i];
                if (TryDeleteFileFast(item.ExtendedPath, item.Attributes, out _, preserveReadOnlyHardlinks: previousInstallSafeMode))
                {
                    localFreedTotal += item.Length;
                    pendingProcessed += item.Length;
                    pendingFreed += item.Length;
                    pendingFiles++;
                }
                else if (!previousInstallSafeMode)
                {
                    pendingProcessed += item.Length;
                    pendingFiles++;
                }

                if (pendingFiles >= FileBatchSize || Environment.TickCount64 - lastFlushTick >= 32)
                    FlushProgress(progress, ref pendingProcessed, ref pendingFreed, ref pendingFiles, ref lastFlushTick);
            }
        }

        unsafe void ScanDirectory(
            string dirExt,
            int depth,
            ref long localFreedTotal,
            ref long pendingProcessed,
            ref long pendingFreed,
            ref int pendingFiles,
            ref long lastFlushTick
        )
        {
            var pattern = JoinChild(dirExt, "*");
            WIN32_FIND_DATAW findData;
            var handle = FindFirstFileExW(
                pattern,
                FindExInfoBasic,
                &findData,
                FindExSearchNameMatch,
                IntPtr.Zero,
                FindFirstExLargeFetch
            );
            if (handle == InvalidHandleValue)
                return;

            FileDeleteNode[]? batch = null;
            var batchCount = 0;
            var pushedBatches = 0;
            var entryIndex = 0;

            try
            {
                do
                {
                    if ((entryIndex++ & 31) == 0)
                        CheckPauseOrCancel(pauseGate, cancellationToken);

                    if (findData.cFileName[0] == '\0' || IsDotOrDotDot(findData.cFileName))
                        continue;

                    var attrs = findData.dwFileAttributes;
                    var isDir = (attrs & FileAttributeDirectory) != 0;
                    var isReparse = (attrs & FileAttributeReparsePoint) != 0;
                    var name = new string(findData.cFileName);

                    if (previousInstallSafeMode && depth == 0 && isDir
                        && name.Equals("$WINDOWS.~BT", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var childExt = JoinChild(dirExt, name);

                    if (isReparse)
                    {
                        if (removeLinks && !previousInstallSafeMode)
                        {
                            if (isDir)
                                TryDeleteEmptyDirectoryFast(childExt, attrs, out _);
                            else
                                TryDeleteFileFast(childExt, attrs, out _);
                        }
                        continue;
                    }

                    if (isDir)
                    {
                        dirsByDepth.Add(new DirNode(childExt, depth + 1, attrs));
                        EnqueueWork(new DeleteWorkItem(childExt, depth + 1));
                        continue;
                    }

                    var length = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                    batch ??= new FileDeleteNode[FileBatchSize];
                    batch[batchCount++] = new FileDeleteNode(childExt, length, attrs);

                    if (batchCount == FileBatchSize)
                    {
                        // Offload file batches to other workers unless backlog is already deep.
                        if (concurrency > 1 && Volatile.Read(ref activeWork) < concurrency * 8)
                        {
                            EnqueueWork(new DeleteWorkItem(batch, batchCount));
                            batch = null;
                            batchCount = 0;
                            pushedBatches++;
                        }
                        else
                        {
                            DeleteFileBatch(
                                batch,
                                batchCount,
                                ref localFreedTotal,
                                ref pendingProcessed,
                                ref pendingFreed,
                                ref pendingFiles,
                                ref lastFlushTick
                            );
                            batchCount = 0;
                        }
                    }
                }
                while (FindNextFileW(handle, &findData));
            }
            finally
            {
                FindClose(handle);
            }

            if (batch is not null && batchCount > 0)
            {
                if (pushedBatches > 0 && concurrency > 1 && Volatile.Read(ref activeWork) < concurrency * 4)
                {
                    EnqueueWork(new DeleteWorkItem(batch, batchCount));
                }
                else
                {
                    DeleteFileBatch(
                        batch,
                        batchCount,
                        ref localFreedTotal,
                        ref pendingProcessed,
                        ref pendingFreed,
                        ref pendingFiles,
                        ref lastFlushTick
                    );
                }
            }
        }

        Parallel.For(
            0,
            concurrency,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            _ =>
            {
                long localFreedTotal = 0;
                long pendingProcessed = 0;
                long pendingFreed = 0;
                int pendingFiles = 0;
                var lastFlushTick = Environment.TickCount64;

                try
                {
                    while (true)
                    {
                        if (Volatile.Read(ref cancelled) != 0)
                            break;

                        if (!workStack.TryPop(out var item))
                        {
                            if (Volatile.Read(ref activeWork) <= 0)
                                break;
                            try
                            {
                                workAvailable.Wait(cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                Interlocked.Exchange(ref cancelled, 1);
                                workAvailable.Release(concurrency);
                                break;
                            }
                            continue;
                        }

                        try
                        {
                            CheckPauseOrCancel(pauseGate, cancellationToken);
                            if (item.DirPath is not null)
                            {
                                ScanDirectory(
                                    item.DirPath,
                                    item.DirDepth,
                                    ref localFreedTotal,
                                    ref pendingProcessed,
                                    ref pendingFreed,
                                    ref pendingFiles,
                                    ref lastFlushTick
                                );
                            }
                            else if (item.FileBatch is not null)
                            {
                                DeleteFileBatch(
                                    item.FileBatch,
                                    item.FileCount,
                                    ref localFreedTotal,
                                    ref pendingProcessed,
                                    ref pendingFreed,
                                    ref pendingFiles,
                                    ref lastFlushTick
                                );
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            Interlocked.Exchange(ref cancelled, 1);
                            workAvailable.Release(concurrency);
                            break;
                        }
                        finally
                        {
                            CompleteWork();
                        }
                    }
                }
                finally
                {
                    FlushProgress(progress, ref pendingProcessed, ref pendingFreed, ref pendingFiles, ref lastFlushTick);
                    if (localFreedTotal != 0)
                        Interlocked.Add(ref totalFreed, localFreedTotal);
                }
            }
        );

        if (Volatile.Read(ref cancelled) != 0 || cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        // Phase B: Remove empty subdirectories bottom-up, parallelizing within each depth level.
        if (!dirsByDepth.IsEmpty)
        {
            var maxDepth = 0;
            foreach (var d in dirsByDepth)
                if (d.Depth > maxDepth)
                    maxDepth = d.Depth;

            var levels = new List<DirNode>[maxDepth + 1];
            foreach (var d in dirsByDepth)
                (levels[d.Depth] ??= []).Add(d);

            for (var depth = maxDepth; depth >= 1; depth--)
            {
                var level = levels[depth];
                if (level is null || level.Count == 0)
                    continue;

                CheckPauseOrCancel(pauseGate, cancellationToken);

                if (level.Count <= 8 || concurrency == 1)
                {
                    foreach (var dir in level)
                    {
                        CheckPauseOrCancel(pauseGate, cancellationToken);
                        TryDeleteEmptyDirectoryFast(dir.ExtendedPath, dir.Attributes, out _);
                    }
                }
                else
                {
                    Parallel.ForEach(
                        level,
                        new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
                        dir =>
                        {
                            pauseGate?.WaitIfPaused(cancellationToken);
                            TryDeleteEmptyDirectoryFast(dir.ExtendedPath, dir.Attributes, out _);
                        }
                    );
                }
            }
        }

        return totalFreed;
    }

    /// <summary>
    ///     Deletes top-level non-reparse files matching <paramref name="searchPattern" /> in parallel.
    /// </summary>
    internal static unsafe long DeleteFilesParallel(
        string directoryPath,
        string searchPattern,
        CancellationToken cancellationToken
    )
    {
        var dirExt = ToExtendedPath(directoryPath);
        var pattern = JoinChild(dirExt, searchPattern);
        var pauseGate = PauseGate.Current;
        var progress = CleanupProgress.Current;
        var files = new List<FileDeleteNode>();

        WIN32_FIND_DATAW findData;
        var handle = FindFirstFileExW(
            pattern,
            FindExInfoBasic,
            &findData,
            FindExSearchNameMatch,
            IntPtr.Zero,
            FindFirstExLargeFetch
        );
        if (handle == InvalidHandleValue)
            return 0;

        try
        {
            do
            {
                CheckPauseOrCancel(pauseGate, cancellationToken);
                var attrs = findData.dwFileAttributes;
                if ((attrs & (FileAttributeDirectory | FileAttributeReparsePoint)) != 0)
                    continue;
                if (findData.cFileName[0] == '\0' || IsDotOrDotDot(findData.cFileName))
                    continue;

                var length = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                files.Add(new FileDeleteNode(JoinChild(dirExt, new string(findData.cFileName)), length, attrs));
            }
            while (FindNextFileW(handle, &findData));
        }
        finally
        {
            FindClose(handle);
        }

        if (files.Count == 0)
            return 0;

        var concurrency = files.Count <= 8 ? 1 : GetDeleteConcurrency(directoryPath);
        long totalFreed = 0;

        if (concurrency == 1)
        {
            long processed = 0, freed = 0;
            var count = 0;
            var lastFlush = Environment.TickCount64;
            try
            {
                foreach (var file in files)
                {
                    CheckPauseOrCancel(pauseGate, cancellationToken);
                    if (TryDeleteFileFast(file.ExtendedPath, file.Attributes, out _))
                    {
                        totalFreed += file.Length;
                        freed += file.Length;
                    }
                    processed += file.Length;
                    count++;
                    if (count >= FileBatchSize || Environment.TickCount64 - lastFlush >= 32)
                        FlushProgress(progress, ref processed, ref freed, ref count, ref lastFlush);
                }
            }
            finally
            {
                FlushProgress(progress, ref processed, ref freed, ref count, ref lastFlush);
            }
            return totalFreed;
        }

        Parallel.ForEach(
            Partitioner.Create(0, files.Count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
            range =>
            {
                long localFreed = 0, processed = 0, freed = 0;
                var count = 0;
                var lastFlush = Environment.TickCount64;
                try
                {
                    for (var i = range.Item1; i < range.Item2; i++)
                    {
                        if ((i & 31) == 0)
                            CheckPauseOrCancel(pauseGate, cancellationToken);

                        var file = files[i];
                        if (TryDeleteFileFast(file.ExtendedPath, file.Attributes, out _))
                        {
                            localFreed += file.Length;
                            freed += file.Length;
                        }
                        processed += file.Length;
                        count++;
                        if (count >= FileBatchSize || Environment.TickCount64 - lastFlush >= 32)
                            FlushProgress(progress, ref processed, ref freed, ref count, ref lastFlush);
                    }
                }
                finally
                {
                    FlushProgress(progress, ref processed, ref freed, ref count, ref lastFlush);
                    if (localFreed != 0)
                        Interlocked.Add(ref totalFreed, localFreed);
                }
            }
        );

        return totalFreed;
    }

    /// <summary>
    ///     High-speed parallel tree size measurement using 64 KiB <c>FindFirstFileExW</c>.
    ///     Optionally rejects any reparse point encountered inside the tree (except when
    ///     <paramref name="allowReparsePointInDirectory" /> returns true for that parent directory)
    ///     and optionally throws on inaccessible subdirectories (<paramref name="ignoreInaccessible" />).
    /// </summary>
    internal static long MeasureTreeParallel(
        string directoryPath,
        CancellationToken cancellationToken,
        bool ignoreInaccessible = true,
        bool rejectReparsePoints = false,
        string? rejectReparseMessage = null,
        string? preparingDetailKey = null,
        Func<string, bool>? allowReparsePointInDirectory = null
    )
    {
        var rootExt = ToExtendedPath(directoryPath);
        var concurrency = GetScanConcurrency(directoryPath);
        var pauseGate = PauseGate.Current;
        var progress = CleanupProgress.Current;

        var workStack = new ConcurrentStack<string>();
        using var workAvailable = new SemaphoreSlim(0);
        var activeWork = 1;
        workStack.Push(rootExt);
        workAvailable.Release();

        long totalBytes = 0;
        Exception? firstError = null;

        void SignalAbort(Exception ex)
        {
            Interlocked.CompareExchange(ref firstError, ex, null);
            workAvailable.Release(concurrency);
        }

        unsafe void ScanOne(string dirExt, ref long localBytes, ref long pendingBytes, ref int pendingFiles, ref int localPrepItems)
        {
            var pattern = JoinChild(dirExt, "*");
            WIN32_FIND_DATAW findData;
            var handle = FindFirstFileExW(
                pattern,
                FindExInfoBasic,
                &findData,
                FindExSearchNameMatch,
                IntPtr.Zero,
                FindFirstExLargeFetch
            );
            if (handle == InvalidHandleValue)
            {
                var err = Marshal.GetLastWin32Error();
                if (!ignoreInaccessible && err is not (ErrorFileNotFound or ErrorNoMoreFiles))
                    throw new IOException(new Win32Exception(err).Message) { HResult = HResultFromWin32(err) };
                return;
            }

            var entryIndex = 0;
            try
            {
                do
                {
                    if ((entryIndex++ & 63) == 0)
                    {
                        if (Volatile.Read(ref firstError) is not null)
                            return;
                        CheckPauseOrCancel(pauseGate, cancellationToken);
                    }

                    if (findData.cFileName[0] == '\0' || IsDotOrDotDot(findData.cFileName))
                        continue;

                    var attrs = findData.dwFileAttributes;
                    var isReparse = (attrs & FileAttributeReparsePoint) != 0;
                    if (isReparse)
                    {
                        if (rejectReparsePoints)
                        {
                            var plainDir = StripExtendedPrefix(dirExt);
                            if (allowReparsePointInDirectory is null || !allowReparsePointInDirectory(plainDir))
                                throw new IOException(rejectReparseMessage ?? "Unexpected reparse point.");
                        }
                        continue;
                    }

                    if (preparingDetailKey is not null)
                    {
                        localPrepItems++;
                        if (localPrepItems >= 64)
                        {
                            progress?.ReportPreparingItems(localPrepItems, preparingDetailKey);
                            localPrepItems = 0;
                        }
                    }

                    if ((attrs & FileAttributeDirectory) != 0)
                    {
                        var childExt = JoinChild(dirExt, new string(findData.cFileName));
                        Interlocked.Increment(ref activeWork);
                        workStack.Push(childExt);
                        workAvailable.Release();
                    }
                    else
                    {
                        var length = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                        localBytes = checked(localBytes + length);
                        pendingBytes += length;
                        pendingFiles++;
                        if (pendingFiles >= 64)
                        {
                            progress?.ReportMeasuredFiles(pendingBytes, pendingFiles);
                            pendingBytes = 0;
                            pendingFiles = 0;
                        }
                    }
                }
                while (FindNextFileW(handle, &findData));
            }
            finally
            {
                FindClose(handle);
            }
        }

        Parallel.For(
            0,
            concurrency,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            _ =>
            {
                long localBytes = 0;
                long pendingBytes = 0;
                var pendingFiles = 0;
                var localPrepItems = 0;
                try
                {
                    while (Volatile.Read(ref firstError) is null)
                    {
                        if (!workStack.TryPop(out var dirExt))
                        {
                            if (Volatile.Read(ref activeWork) <= 0)
                                break;
                            try
                            {
                                workAvailable.Wait(cancellationToken);
                            }
                            catch (OperationCanceledException ex)
                            {
                                SignalAbort(ex);
                                break;
                            }
                            continue;
                        }

                        try
                        {
                            CheckPauseOrCancel(pauseGate, cancellationToken);
                            ScanOne(dirExt, ref localBytes, ref pendingBytes, ref pendingFiles, ref localPrepItems);
                        }
                        catch (Exception ex)
                        {
                            SignalAbort(ex);
                            break;
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref activeWork) == 0)
                                workAvailable.Release(concurrency);
                        }
                    }
                }
                finally
                {
                    if (pendingFiles > 0 || pendingBytes > 0)
                        progress?.ReportMeasuredFiles(pendingBytes, pendingFiles);
                    if (localPrepItems > 0 && preparingDetailKey is not null)
                        progress?.ReportPreparingItems(localPrepItems, preparingDetailKey);
                    if (localBytes != 0)
                        Interlocked.Add(ref totalBytes, localBytes);
                }
            }
        );

        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();

        cancellationToken.ThrowIfCancellationRequested();
        return totalBytes;
    }

    internal readonly record struct CollectedDir(
        string SourceExt,
        string TargetExt,
        int Depth,
        uint Attributes
    );

    internal readonly record struct CollectedFile(
        string SourceExt,
        string TargetExt,
        long Length,
        uint Attributes,
        long CreationTimeFt,
        long LastWriteTimeFt
    );

    internal readonly record struct CollectedLink(
        string SourceExt,
        string TargetExt,
        bool IsDirectory,
        uint ReparseTag = 0,
        uint Attributes = 0
    );

    internal sealed class CollectedTree
    {
        public List<CollectedDir> Directories { get; } = [];
        public List<CollectedFile> Files { get; } = [];
        public List<CollectedLink> Links { get; } = [];
        public long TotalBytes { get; set; }
    }

    internal static bool IsWofRegularFile(bool isDirectory, uint attributes, uint reparseTag) =>
        !isDirectory
        && (attributes & FileAttributeReparsePoint) != 0
        && reparseTag == ReparsePointInfo.TagWof
        && (attributes & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) == 0;

    /// <summary>
    ///     Collects all directories, files (with size, attributes, and FILETIME timestamps),
    ///     and reparse points in a single parallel pass using 64 KiB <c>FindFirstFileExW</c>.
    /// </summary>
    internal static CollectedTree CollectTreeParallel(
        string sourceRoot,
        string targetRoot,
        CancellationToken cancellationToken
    )
    {
        var sourceRootExt = ToExtendedPath(sourceRoot);
        var targetRootExt = ToExtendedPath(targetRoot);
        var concurrency = GetScanConcurrency(sourceRoot);

        var workStack = new ConcurrentStack<(string SrcExt, string DstExt, int Depth)>();
        using var workAvailable = new SemaphoreSlim(0);
        var activeWork = 1;
        workStack.Push((sourceRootExt, targetRootExt, 0));
        workAvailable.Release();

        var dirBag = new ConcurrentBag<CollectedDir>();
        var fileBag = new ConcurrentBag<CollectedFile>();
        var linkBag = new ConcurrentBag<CollectedLink>();
        long totalBytes = 0;
        Exception? firstError = null;

        void SignalAbort(Exception ex)
        {
            Interlocked.CompareExchange(ref firstError, ex, null);
            workAvailable.Release(concurrency);
        }

        unsafe void ScanOne(string srcExt, string dstExt, int depth, ref long localBytes)
        {
            var pattern = JoinChild(srcExt, "*");
            WIN32_FIND_DATAW findData;
            var handle = FindFirstFileExW(
                pattern,
                FindExInfoBasic,
                &findData,
                FindExSearchNameMatch,
                IntPtr.Zero,
                FindFirstExLargeFetch
            );
            if (handle == InvalidHandleValue)
            {
                var err = Marshal.GetLastWin32Error();
                if (err is ErrorFileNotFound or ErrorNoMoreFiles)
                    return;
                throw new IOException(new Win32Exception(err).Message) { HResult = HResultFromWin32(err) };
            }

            var idx = 0;
            try
            {
                do
                {
                    if ((idx++ & 63) == 0)
                    {
                        if (Volatile.Read(ref firstError) is not null)
                            return;
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (findData.cFileName[0] == '\0' || IsDotOrDotDot(findData.cFileName))
                        continue;

                    var attrs = findData.dwFileAttributes;
                    var isDir = (attrs & FileAttributeDirectory) != 0;
                    var name = new string(findData.cFileName);
                    var childSrc = JoinChild(srcExt, name);
                    var childDst = JoinChild(dstExt, name);

                    var isReparse = (attrs & FileAttributeReparsePoint) != 0;
                    var hasRecallAttr = (attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0;
                    var reparseTag = isReparse ? findData.dwReserved0 : 0u;

                    if (isReparse || hasRecallAttr)
                    {
                        // WOF-compressed regular files (0x80000017 without cloud recall attributes)
                        // transparently decompress on normal read; collect them as regular files.
                        if (IsWofRegularFile(isDir, attrs, reparseTag))
                        {
                            var wofLength = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                            fileBag.Add(new CollectedFile(
                                childSrc,
                                childDst,
                                wofLength,
                                attrs,
                                findData.ftCreationTime.ToInt64(),
                                findData.ftLastWriteTime.ToInt64()
                            ));
                            localBytes = checked(localBytes + wofLength);
                            continue;
                        }

                        linkBag.Add(new CollectedLink(childSrc, childDst, isDir, reparseTag, attrs));
                        continue;
                    }

                    if (isDir)
                    {
                        var nextDepth = depth + 1;
                        dirBag.Add(new CollectedDir(childSrc, childDst, nextDepth, attrs));
                        Interlocked.Increment(ref activeWork);
                        workStack.Push((childSrc, childDst, nextDepth));
                        workAvailable.Release();
                    }
                    else
                    {
                        var length = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
                        fileBag.Add(new CollectedFile(
                            childSrc,
                            childDst,
                            length,
                            attrs,
                            findData.ftCreationTime.ToInt64(),
                            findData.ftLastWriteTime.ToInt64()
                        ));
                        localBytes = checked(localBytes + length);
                    }
                }
                while (FindNextFileW(handle, &findData));
            }
            finally
            {
                FindClose(handle);
            }
        }

        Parallel.For(
            0,
            concurrency,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            _ =>
            {
                long localBytes = 0;
                try
                {
                    while (Volatile.Read(ref firstError) is null)
                    {
                        if (!workStack.TryPop(out var item))
                        {
                            if (Volatile.Read(ref activeWork) <= 0)
                                break;
                            try
                            {
                                workAvailable.Wait(cancellationToken);
                            }
                            catch (OperationCanceledException ex)
                            {
                                SignalAbort(ex);
                                break;
                            }
                            continue;
                        }

                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            ScanOne(item.SrcExt, item.DstExt, item.Depth, ref localBytes);
                        }
                        catch (Exception ex)
                        {
                            SignalAbort(ex);
                            break;
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref activeWork) == 0)
                                workAvailable.Release(concurrency);
                        }
                    }
                }
                finally
                {
                    if (localBytes != 0)
                        Interlocked.Add(ref totalBytes, localBytes);
                }
            }
        );

        if (firstError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
        cancellationToken.ThrowIfCancellationRequested();

        var tree = new CollectedTree { TotalBytes = totalBytes };
        tree.Directories.AddRange(dirBag);
        tree.Files.AddRange(fileBag);
        tree.Links.AddRange(linkBag);
        return tree;
    }

    /// <summary>
    ///     Creates collected target directories top-down by depth (in parallel within each depth level)
    ///     and records every directory newly created by this call for rollback.
    /// </summary>
    internal static void CreateTargetDirectoriesByDepth(
        List<CollectedDir> directories,
        string targetRoot,
        ConcurrentBag<(string ExtendedPath, int Depth)> createdDirs,
        CancellationToken cancellationToken
    )
    {
        if (directories.Count == 0)
            return;

        var maxDepth = 0;
        foreach (var d in directories)
            if (d.Depth > maxDepth)
                maxDepth = d.Depth;

        var levels = new List<CollectedDir>[maxDepth + 1];
        foreach (var d in directories)
            (levels[d.Depth] ??= []).Add(d);

        var concurrency = GetDeleteConcurrency(targetRoot);

        for (var depth = 1; depth <= maxDepth; depth++)
        {
            var level = levels[depth];
            if (level is null || level.Count == 0)
                continue;

            cancellationToken.ThrowIfCancellationRequested();

            if (level.Count <= 8 || concurrency == 1)
            {
                foreach (var dir in level)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    EnsureDirectory(dir.TargetExt, dir.Depth, createdDirs);
                }
            }
            else
            {
                Parallel.ForEach(
                    level,
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = cancellationToken },
                    dir => EnsureDirectory(dir.TargetExt, dir.Depth, createdDirs)
                );
            }
        }
    }

    private static void EnsureDirectory(
        string extendedPath,
        int depth,
        ConcurrentBag<(string ExtendedPath, int Depth)> createdDirs
    )
    {
        if (CreateDirectoryW(extendedPath, IntPtr.Zero))
        {
            createdDirs.Add((extendedPath, depth));
            return;
        }

        var err = Marshal.GetLastWin32Error();
        if (err == 183) // ERROR_ALREADY_EXISTS
        {
            var attrs = GetFileAttributesW(extendedPath);
            if (attrs != uint.MaxValue && (attrs & FileAttributeDirectory) != 0)
                return;
        }

        throw new IOException(new Win32Exception(err).Message) { HResult = HResultFromWin32(err) };
    }

    /// <summary>
    ///     Size-stratified parallel file copy engine:
    ///     small/medium files (&lt;= 2 MiB) copy across SSD-aware worker threads with thread-local
    ///     512 KiB buffers, inline attribute creation, NTFS pre-allocation, and handle-based <c>SetFileTime</c>;
    ///     large files (&gt; 2 MiB) copy using 4 MiB double-buffered pipelined read/write.
    /// </summary>
    internal static void CopyFilesParallel(
        List<CollectedFile> files,
        string sourceRoot,
        string targetRoot,
        bool preserveAllAttributes,
        bool skipIfIdenticalTarget,
        bool verifyExactLength,
        string? verificationFailedMessage,
        Func<string, Exception, Exception>? wrapCopyError,
        ConcurrentBag<string> createdFiles,
        Action<long>? onCopiedBytesChanged,
        CancellationToken cancellationToken
    )
    {
        if (files.Count == 0)
            return;

        var (smallWorkers, largeWorkers) = GetCopyConcurrency(sourceRoot, targetRoot);

        var smallFiles = new List<CollectedFile>(files.Count);
        var largeFiles = new List<CollectedFile>();
        foreach (var f in files)
        {
            if (f.Length > LargeFileThresholdBytes)
                largeFiles.Add(f);
            else
                smallFiles.Add(f);
        }

        long copiedBytes = 0;
        long lastReportTick = Environment.TickCount64;
        long totalBytes = 0;
        foreach (var f in files)
            totalBytes += f.Length;

        void ReportDelta(long delta)
        {
            if (delta <= 0 || onCopiedBytesChanged is null)
                return;
            var total = Interlocked.Add(ref copiedBytes, delta);
            var now = Environment.TickCount64;
            var prev = Volatile.Read(ref lastReportTick);
            if (total >= totalBytes || now - prev >= 100)
            {
                if (Interlocked.CompareExchange(ref lastReportTick, now, prev) == prev || total >= totalBytes)
                    onCopiedBytesChanged(total);
            }
        }

        // 1. Small/medium files: parallel workers with a single thread-local rented buffer each.
        if (smallFiles.Count > 0)
        {
            var workerCount = Math.Min(smallWorkers, smallFiles.Count);
            if (workerCount <= 1)
            {
                var buffer = ArrayPool<byte>.Shared.Rent(SmallFileBufferBytes);
                try
                {
                    foreach (var file in smallFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        CopySmallFile(
                            file,
                            buffer,
                            preserveAllAttributes,
                            skipIfIdenticalTarget,
                            verifyExactLength,
                            verificationFailedMessage,
                            wrapCopyError,
                            createdFiles,
                            ReportDelta,
                            cancellationToken
                        );
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            else
            {
                var nextIndex = -1;
                Exception? firstError = null;
                Parallel.For(
                    0,
                    workerCount,
                    new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                    _ =>
                    {
                        var buffer = ArrayPool<byte>.Shared.Rent(SmallFileBufferBytes);
                        try
                        {
                            while (Volatile.Read(ref firstError) is null)
                            {
                                if (cancellationToken.IsCancellationRequested)
                                {
                                    Interlocked.CompareExchange(ref firstError, new OperationCanceledException(cancellationToken), null);
                                    break;
                                }

                                var idx = Interlocked.Increment(ref nextIndex);
                                if (idx >= smallFiles.Count)
                                    break;

                                try
                                {
                                    CopySmallFile(
                                        smallFiles[idx],
                                        buffer,
                                        preserveAllAttributes,
                                        skipIfIdenticalTarget,
                                        verifyExactLength,
                                        verificationFailedMessage,
                                        wrapCopyError,
                                        createdFiles,
                                        ReportDelta,
                                        cancellationToken
                                    );
                                }
                                catch (Exception ex)
                                {
                                    Interlocked.CompareExchange(ref firstError, ex, null);
                                    break;
                                }
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                );

                if (firstError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
        }

        // 2. Large files (> 2 MiB): double-buffered 4 MiB pipelined read/write.
        if (largeFiles.Count > 0)
        {
            var workerCount = Math.Min(largeWorkers, largeFiles.Count);
            if (workerCount <= 1)
            {
                foreach (var file in largeFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CopyLargeFilePipelined(
                        file,
                        preserveAllAttributes,
                        skipIfIdenticalTarget,
                        verifyExactLength,
                        verificationFailedMessage,
                        wrapCopyError,
                        createdFiles,
                        ReportDelta,
                        cancellationToken
                    );
                }
            }
            else
            {
                var nextIndex = -1;
                Exception? firstError = null;
                Parallel.For(
                    0,
                    workerCount,
                    new ParallelOptions { MaxDegreeOfParallelism = workerCount },
                    _ =>
                    {
                        while (Volatile.Read(ref firstError) is null)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                Interlocked.CompareExchange(ref firstError, new OperationCanceledException(cancellationToken), null);
                                break;
                            }

                            var idx = Interlocked.Increment(ref nextIndex);
                            if (idx >= largeFiles.Count)
                                break;

                            try
                            {
                                CopyLargeFilePipelined(
                                    largeFiles[idx],
                                    preserveAllAttributes,
                                    skipIfIdenticalTarget,
                                    verifyExactLength,
                                    verificationFailedMessage,
                                    wrapCopyError,
                                    createdFiles,
                                    ReportDelta,
                                    cancellationToken
                                );
                            }
                            catch (Exception ex)
                            {
                                Interlocked.CompareExchange(ref firstError, ex, null);
                                break;
                            }
                        }
                    }
                );

                if (firstError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
        }

        // Final progress flush so callers always see 100% of copied bytes.
        onCopiedBytesChanged?.Invoke(Volatile.Read(ref copiedBytes));
    }

    private static uint ComputeTargetFileAttributes(uint sourceAttributes, bool preserveAllAttributes)
    {
        if (preserveAllAttributes)
        {
            const uint copyable = FileAttributeReadOnly | FileAttributeHidden | FileAttributeSystem | FileAttributeArchive;
            var filtered = sourceAttributes & copyable;
            return filtered == 0 ? FileAttributeNormal : filtered;
        }

        return (sourceAttributes & FileAttributeReadOnly) != 0
            ? FileAttributeReadOnly
            : FileAttributeNormal;
    }

    private static unsafe bool TryCheckIdenticalTarget(CollectedFile file, out bool exists)
    {
        WIN32_FILE_ATTRIBUTE_DATA data;
        if (!GetFileAttributesExW(file.TargetExt, 0, &data))
        {
            exists = false;
            return false;
        }

        exists = true;
        if ((data.dwFileAttributes & FileAttributeDirectory) != 0)
            return false;

        var targetLen = ((long)data.nFileSizeHigh << 32) | data.nFileSizeLow;
        return targetLen == file.Length && data.ftLastWriteTime.ToInt64() == file.LastWriteTimeFt;
    }

    private static unsafe void CopySmallFile(
        CollectedFile file,
        byte[] buffer,
        bool preserveAllAttributes,
        bool skipIfIdenticalTarget,
        bool verifyExactLength,
        string? verificationFailedMessage,
        Func<string, Exception, Exception>? wrapCopyError,
        ConcurrentBag<string> createdFiles,
        Action<long> reportDelta,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var overwritingExisting = false;
            if (skipIfIdenticalTarget)
            {
                if (TryCheckIdenticalTarget(file, out var targetExists))
                {
                    reportDelta(file.Length);
                    return;
                }
                if (targetExists)
                {
                    overwritingExisting = true;
                    SetFileAttributesW(file.TargetExt, FileAttributeNormal);
                }
            }

            using var srcHandle = CreateFileW(
                file.SourceExt,
                GenericRead,
                FileShareRead,
                IntPtr.Zero,
                OpenExisting,
                FileFlagSequentialScan,
                IntPtr.Zero
            );
            if (srcHandle.IsInvalid)
                ThrowWin32(Marshal.GetLastWin32Error());

            var desiredAttrs = ComputeTargetFileAttributes(file.Attributes, preserveAllAttributes);
            using var dstHandle = CreateFileW(
                file.TargetExt,
                GenericWrite,
                0,
                IntPtr.Zero,
                overwritingExisting ? CreateAlways : CreateNew,
                desiredAttrs | FileFlagSequentialScan,
                IntPtr.Zero
            );
            if (dstHandle.IsInvalid)
                ThrowWin32(Marshal.GetLastWin32Error());

            if (!overwritingExisting)
                createdFiles.Add(file.TargetExt);

            var preallocated = file.Length > PreallocateThresholdBytes;
            if (preallocated)
                TryPreallocate(dstHandle, file.Length);

            long written = 0;
            var pauseGate = PauseGate.Current;
            fixed (byte* ptr = buffer)
            {
                while (true)
                {
                    CheckPauseOrCancel(pauseGate, cancellationToken);
                    if (!ReadFile(srcHandle, ptr, (uint)buffer.Length, out var bytesRead, IntPtr.Zero))
                        ThrowWin32(Marshal.GetLastWin32Error());
                    if (bytesRead == 0)
                        break;

                    WriteAll(dstHandle, ptr, bytesRead);
                    written += bytesRead;
                }
            }

            if (verifyExactLength && written != file.Length)
                throw new IOException(verificationFailedMessage ?? "File length changed during copy.");
            if (preallocated && written < file.Length)
                TryPreallocate(dstHandle, written);

            var creation = file.CreationTimeFt;
            var lastWrite = file.LastWriteTimeFt;
            SetFileTime(dstHandle, preserveAllAttributes ? &creation : null, null, &lastWrite);

            dstHandle.Dispose();
            if (overwritingExisting && desiredAttrs != FileAttributeNormal)
                SetFileAttributesW(file.TargetExt, desiredAttrs);

            reportDelta(written);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (wrapCopyError is not null && ex is IOException or UnauthorizedAccessException)
        {
            throw wrapCopyError(StripExtendedPrefix(file.SourceExt), ex);
        }
    }

    private static unsafe void CopyLargeFilePipelined(
        CollectedFile file,
        bool preserveAllAttributes,
        bool skipIfIdenticalTarget,
        bool verifyExactLength,
        string? verificationFailedMessage,
        Func<string, Exception, Exception>? wrapCopyError,
        ConcurrentBag<string> createdFiles,
        Action<long> reportDelta,
        CancellationToken cancellationToken
    )
    {
        var buf = ArrayPool<byte>.Shared.Rent(LargeFileBufferBytes);
        try
        {
            var overwritingExisting = false;
            if (skipIfIdenticalTarget)
            {
                if (TryCheckIdenticalTarget(file, out var targetExists))
                {
                    reportDelta(file.Length);
                    return;
                }
                if (targetExists)
                {
                    overwritingExisting = true;
                    SetFileAttributesW(file.TargetExt, FileAttributeNormal);
                }
            }

            using var srcHandle = CreateFileW(
                file.SourceExt,
                GenericRead,
                FileShareRead,
                IntPtr.Zero,
                OpenExisting,
                FileFlagSequentialScan,
                IntPtr.Zero
            );
            if (srcHandle.IsInvalid)
                ThrowWin32(Marshal.GetLastWin32Error());

            var desiredAttrs = ComputeTargetFileAttributes(file.Attributes, preserveAllAttributes);
            using var dstHandle = CreateFileW(
                file.TargetExt,
                GenericWrite,
                0,
                IntPtr.Zero,
                overwritingExisting ? CreateAlways : CreateNew,
                desiredAttrs | FileFlagSequentialScan,
                IntPtr.Zero
            );
            if (dstHandle.IsInvalid)
                ThrowWin32(Marshal.GetLastWin32Error());

            if (!overwritingExisting)
                createdFiles.Add(file.TargetExt);

            TryPreallocate(dstHandle, file.Length);

            long totalWritten = 0;
            var pauseGate = PauseGate.Current;
            while (true)
            {
                CheckPauseOrCancel(pauseGate, cancellationToken);
                var currentRead = ReadChunkManaged(srcHandle, buf, LargeFileBufferBytes);
                if (currentRead == 0)
                    break;
                WriteChunkManaged(dstHandle, buf, currentRead);
                totalWritten += currentRead;
                reportDelta(currentRead);
            }

            if (verifyExactLength && totalWritten != file.Length)
                throw new IOException(verificationFailedMessage ?? "File length changed during copy.");
            if (totalWritten < file.Length)
                TryPreallocate(dstHandle, totalWritten);

            var creation = file.CreationTimeFt;
            var lastWrite = file.LastWriteTimeFt;
            SetFileTime(dstHandle, preserveAllAttributes ? &creation : null, null, &lastWrite);

            dstHandle.Dispose();
            if (overwritingExisting && desiredAttrs != FileAttributeNormal)
                SetFileAttributesW(file.TargetExt, desiredAttrs);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (wrapCopyError is not null && ex is IOException or UnauthorizedAccessException)
        {
            throw wrapCopyError(StripExtendedPrefix(file.SourceExt), ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static unsafe uint ReadChunkManaged(SafeFileHandle handle, byte[] buffer, int count)
    {
        fixed (byte* ptr = buffer)
        {
            if (!ReadFile(handle, ptr, (uint)count, out var read, IntPtr.Zero))
                ThrowWin32(Marshal.GetLastWin32Error());
            return read;
        }
    }

    private static unsafe void WriteChunkManaged(SafeFileHandle handle, byte[] buffer, uint count)
    {
        fixed (byte* ptr = buffer)
            WriteAll(handle, ptr, count);
    }

    private static unsafe void WriteAll(SafeFileHandle handle, byte* ptr, uint count)
    {
        uint offset = 0;
        while (offset < count)
        {
            if (!WriteFile(handle, ptr + offset, count - offset, out var written, IntPtr.Zero) || written == 0)
                ThrowWin32(Marshal.GetLastWin32Error());
            offset += written;
        }
    }

    private static unsafe void TryPreallocate(SafeFileHandle handle, long length)
    {
        SetFileInformationByHandle(handle, FileEndOfFileInfoClass, &length, sizeof(long));
    }

    /// <summary>
    ///     Deletes collected source links, files, and empty directories in parallel after a successful switch.
    ///     Returns human-readable descriptions of any locked/inaccessible leftovers.
    /// </summary>
    internal static List<string> DeleteCollectedSourceParallel(
        string sourceRoot,
        CollectedTree tree,
        bool deleteLinks,
        bool deleteSourceRoot = true
    )
    {
        var leftovers = new ConcurrentBag<string>();
        var concurrency = GetDeleteConcurrency(sourceRoot);

        // 1. Unlink symlinks/junctions (never recursing into targets).
        if (deleteLinks && tree.Links.Count > 0)
        {
            Parallel.ForEach(
                tree.Links,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(concurrency, tree.Links.Count) },
                link =>
                {
                    var ok = link.IsDirectory
                        ? TryDeleteEmptyDirectoryFast(link.SourceExt, FileAttributeReparsePoint, out var err)
                        : TryDeleteFileFast(link.SourceExt, FileAttributeReparsePoint, out err);
                    if (!ok)
                        leftovers.Add($"{StripExtendedPrefix(link.SourceExt)} ({DescribeWin32(err)})");
                }
            );
        }

        // 2. Delete files in parallel.
        if (tree.Files.Count > 0)
        {
            if (tree.Files.Count <= 8 || concurrency == 1)
            {
                foreach (var f in tree.Files)
                {
                    if (!TryDeleteFileFast(f.SourceExt, f.Attributes, out var err))
                        leftovers.Add($"{StripExtendedPrefix(f.SourceExt)} ({DescribeWin32(err)})");
                }
            }
            else
            {
                Parallel.ForEach(
                    Partitioner.Create(0, tree.Files.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                    range =>
                    {
                        for (var i = range.Item1; i < range.Item2; i++)
                        {
                            var f = tree.Files[i];
                            if (!TryDeleteFileFast(f.SourceExt, f.Attributes, out var err))
                                leftovers.Add($"{StripExtendedPrefix(f.SourceExt)} ({DescribeWin32(err)})");
                        }
                    }
                );
            }
        }

        // 3. Delete empty subdirectories bottom-up by depth.
        if (tree.Directories.Count > 0)
        {
            var maxDepth = 0;
            foreach (var d in tree.Directories)
                if (d.Depth > maxDepth)
                    maxDepth = d.Depth;

            var levels = new List<CollectedDir>[maxDepth + 1];
            foreach (var d in tree.Directories)
                (levels[d.Depth] ??= []).Add(d);

            for (var depth = maxDepth; depth >= 1; depth--)
            {
                var level = levels[depth];
                if (level is null || level.Count == 0)
                    continue;

                if (level.Count <= 8 || concurrency == 1)
                {
                    foreach (var dir in level)
                    {
                        if (!TryDeleteEmptyDirectoryFast(dir.SourceExt, dir.Attributes, out var err) && err != ErrorDirNotEmpty)
                            leftovers.Add($"{StripExtendedPrefix(dir.SourceExt)} ({DescribeWin32(err)})");
                    }
                }
                else
                {
                    Parallel.ForEach(
                        level,
                        new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                        dir =>
                        {
                            if (!TryDeleteEmptyDirectoryFast(dir.SourceExt, dir.Attributes, out var err) && err != ErrorDirNotEmpty)
                                leftovers.Add($"{StripExtendedPrefix(dir.SourceExt)} ({DescribeWin32(err)})");
                        }
                    );
                }
            }
        }

        if (deleteSourceRoot)
        {
            var rootExt = ToExtendedPath(sourceRoot);
            if (!TryDeleteEmptyDirectoryFast(rootExt, knownAttributes: 0, out var rootErr) && rootErr != ErrorDirNotEmpty)
                leftovers.Add($"{sourceRoot} ({DescribeWin32(rootErr)})");
        }

        return leftovers.ToList();
    }

    /// <summary>
    ///     Best-effort parallel rollback of files, symlinks, and directories newly created during a failed/cancelled copy.
    /// </summary>
    internal static void RollBackCreatedParallel(
        string targetRoot,
        ConcurrentBag<string> createdFiles,
        ConcurrentBag<(string ExtendedPath, int Depth)> createdDirs,
        ConcurrentBag<(string ExtendedPath, bool IsDirectory)>? createdLinks = null
    )
    {
        var concurrency = GetDeleteConcurrency(targetRoot);

        if (createdLinks is not null && !createdLinks.IsEmpty)
        {
            foreach (var (linkExt, isDir) in createdLinks)
            {
                if (isDir)
                    TryDeleteEmptyDirectoryFast(linkExt, knownAttributes: 0, out _);
                else
                    TryDeleteFileFast(linkExt, FileAttributeReparsePoint, out _);
            }
        }

        if (!createdFiles.IsEmpty)
        {
            var fileList = createdFiles.ToArray();
            if (fileList.Length <= 8 || concurrency == 1)
            {
                foreach (var f in fileList)
                    TryDeleteFileFast(f, FileAttributeReadOnly, out _);
            }
            else
            {
                Parallel.ForEach(
                    fileList,
                    new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                    f => TryDeleteFileFast(f, FileAttributeReadOnly, out _)
                );
            }
        }

        if (!createdDirs.IsEmpty)
        {
            var maxDepth = 0;
            foreach (var (_, depth) in createdDirs)
                if (depth > maxDepth)
                    maxDepth = depth;

            var levels = new List<string>[maxDepth + 1];
            foreach (var (path, depth) in createdDirs)
                (levels[depth] ??= []).Add(path);

            for (var depth = maxDepth; depth >= 0; depth--)
            {
                var level = levels[depth];
                if (level is null || level.Count == 0)
                    continue;

                if (level.Count <= 8 || concurrency == 1)
                {
                    foreach (var d in level)
                        TryDeleteEmptyDirectoryFast(d, knownAttributes: 0, out _);
                }
                else
                {
                    Parallel.ForEach(
                        level,
                        new ParallelOptions { MaxDegreeOfParallelism = concurrency },
                        d => TryDeleteEmptyDirectoryFast(d, knownAttributes: 0, out _)
                    );
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckPauseOrCancel(PauseGate? pauseGate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        pauseGate?.WaitIfPaused(cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FlushProgress(
        CleanupProgressTracker? progress,
        ref long pendingProcessed,
        ref long pendingFreed,
        ref int pendingFiles,
        ref long lastFlushTick
    )
    {
        if (pendingFiles > 0 || pendingProcessed > 0 || pendingFreed > 0)
        {
            progress?.ReportBytesDelta(pendingProcessed, pendingFreed, pendingFiles);
            pendingProcessed = 0;
            pendingFreed = 0;
            pendingFiles = 0;
            lastFlushTick = Environment.TickCount64;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsDotOrDotDot(char* name) =>
        name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0'));

    private static int HResultFromWin32(int win32Error) =>
        win32Error <= 0 ? win32Error : unchecked((int)(0x80070000 | ((uint)win32Error & 0xFFFF)));

    private static string DescribeWin32(int win32Error)
    {
        var hr = HResultFromWin32(win32Error);
        var msg = new Win32Exception(win32Error).Message;
        return $"{msg} (0x{hr:X8})";
    }

    private static void ThrowWin32(int win32Error)
    {
        var hr = HResultFromWin32(win32Error);
        var message = new Win32Exception(win32Error).Message;
        if (win32Error == ErrorAccessDenied)
            throw new UnauthorizedAccessException(message) { HResult = hr };
        throw new IOException(message, hr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileTime
    {
        public uint Low;
        public uint High;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly long ToInt64() => ((long)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public Win32FileTime ftCreationTime;
        public Win32FileTime ftLastAccessTime;
        public Win32FileTime ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        public fixed char cFileName[260];
        public fixed char cAlternateFileName[14];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_FILE_ATTRIBUTE_DATA
    {
        public uint dwFileAttributes;
        public Win32FileTime ftCreationTime;
        public Win32FileTime ftLastAccessTime;
        public Win32FileTime ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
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
    private static extern unsafe IntPtr FindFirstFileExW(
        string lpFileName,
        int fInfoLevelId,
        WIN32_FIND_DATAW* lpFindFileData,
        int fSearchOp,
        IntPtr lpSearchFilter,
        uint dwAdditionalFlags
    );

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool FindNextFileW(IntPtr hFindFile, WIN32_FIND_DATAW* lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool ReadFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool WriteFile(
        SafeFileHandle hFile,
        byte* lpBuffer,
        uint nNumberOfBytesToWrite,
        out uint lpNumberOfBytesWritten,
        IntPtr lpOverlapped
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        int fileInformationClass,
        void* lpFileInformation,
        uint dwBufferSize
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetFileTime(
        SafeFileHandle hFile,
        long* lpCreationTime,
        long* lpLastAccessTime,
        long* lpLastWriteTime
    );

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetFileAttributesExW(
        string lpFileName,
        int fInfoLevelId,
        WIN32_FILE_ATTRIBUTE_DATA* lpFileInformation
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out ByHandleFileInformation lpFileInformation
    );
}
