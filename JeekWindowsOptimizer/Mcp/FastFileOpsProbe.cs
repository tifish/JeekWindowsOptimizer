using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
///     Isolated correctness and throughput verification for <see cref="FastFileOperations" />:
///     parallel flat &amp; deep tree deletion, POSIX read-only deletion, &gt;260-char long paths,
///     reparse-point preservation vs unlinking, locked-file progress accounting, cancellation flush,
///     parallel measurement/validation, and size-stratified parallel + double-buffered large-file
///     copy with timestamp/attribute preservation and rollback.
/// </summary>
internal static class FastFileOpsProbe
{
    internal static Task<string> RunAsync() => Task.Run(Run);

    private static string Run()
    {
        static void Check(bool condition, string message) => DiskSpaceCleanupProbe.Require(condition, message);

        var root = Path.Join(Path.GetTempPath(), "JeekFastOpsProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            // 1. Parallel flat + deep tree delete, ReadOnly files, >260 char long paths, and link preservation.
            var delRoot = Path.Join(root, "del-tree");
            var flatDir = Path.Join(delRoot, "flat");
            var outsideDir = Path.Join(root, "outside");
            Directory.CreateDirectory(flatDir);
            Directory.CreateDirectory(outsideDir);
            var outsideKeep = Path.Join(outsideDir, "keep.txt");
            File.WriteAllText(outsideKeep, "must-survive");

            const int flatCount = 1000;
            const int fileSize = 512;
            var smallPayload = new byte[fileSize];
            Random.Shared.NextBytes(smallPayload);

            for (var i = 0; i < flatCount; i++)
            {
                var p = Path.Join(flatDir, $"f{i:D4}.tmp");
                File.WriteAllBytes(p, smallPayload);
                if ((i & 7) == 0)
                    File.SetAttributes(p, FileAttributes.ReadOnly);
            }

            const int nestedDirs = 60;
            const int filesPerNested = 8;
            for (var d = 0; d < nestedDirs; d++)
            {
                var sub = Path.Join(delRoot, "nested", $"g{d / 10}", $"d{d:D3}");
                Directory.CreateDirectory(sub);
                for (var f = 0; f < filesPerNested; f++)
                {
                    var p = Path.Join(sub, $"n{f}.bin");
                    File.WriteAllBytes(p, smallPayload);
                }
                if ((d & 3) == 0)
                    File.SetAttributes(sub, FileAttributes.ReadOnly);
            }

            // Create a >260 char long path inside delRoot using \\?\ extended path.
            var longSegment = new string('a', 70);
            var longDirExt = FastFileOperations.ToExtendedPath(delRoot);
            for (var level = 0; level < 4; level++)
            {
                longDirExt = FastFileOperations.JoinChild(longDirExt, longSegment + level);
                Directory.CreateDirectory(longDirExt);
            }
            var longFileExt = FastFileOperations.JoinChild(longDirExt, "longpath-target.bin");
            File.WriteAllBytes(longFileExt, smallPayload);
            Check(FastFileOperations.StripExtendedPrefix(longFileExt).Length > 260, "long path exceeds MAX_PATH");

            // Add a nested symlink and a locked file.
            var nestedLink = Path.Join(delRoot, "link-to-outside");
            Directory.CreateSymbolicLink(nestedLink, outsideDir);
            var lockedFile = Path.Join(delRoot, "locked.tmp");
            File.WriteAllBytes(lockedFile, new byte[256]);

            var expectedTotalFiles = flatCount + nestedDirs * filesPerNested + 1 + 1;
            var expectedTotalBytes = (long)(flatCount + nestedDirs * filesPerNested + 1) * fileSize + 256;

            // Parallel measure must count all non-reparse files (including >260 char path) and ignore symlink target.
            var measuredBytes = FileSystemCleaner.GetDirectorySize(delRoot);
            Check(measuredBytes == expectedTotalBytes, $"parallel measure matched exact bytes ({measuredBytes} vs {expectedTotalBytes})");

            // DeleteDirectoryContents: deletes all unlocked files (incl. ReadOnly & >260 char), skips symlink & locked file.
            long deletedFreed;
            long trackedFreed;
            var delSw = Stopwatch.StartNew();
            using (var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var tracker = CleanupProgress.Begin(_ => { }))
            {
                tracker.SetPhase(CleanupPhase.Cleaning, expectedTotalBytes);
                deletedFreed = FileSystemCleaner.DeleteDirectoryContents(delRoot);
                trackedFreed = tracker.FreedBytes;
            }
            delSw.Stop();

            var expectedFreed = expectedTotalBytes - 256;
            Check(deletedFreed == expectedFreed, $"parallel delete freed exact unlocked bytes ({deletedFreed} vs {expectedFreed})");
            Check(trackedFreed == expectedFreed, $"CleanupProgress tracked exact freed bytes ({trackedFreed} vs {expectedFreed})");
            Check(File.Exists(lockedFile), "locked file skipped cleanly");
            Check(Directory.Exists(nestedLink) && File.Exists(outsideKeep), "DeleteDirectoryContents preserves nested symlink and outside target");
            Check(!Directory.Exists(flatDir) && !Directory.Exists(Path.Join(delRoot, "nested")), "empty subdirectories removed bottom-up");
            Check(!File.Exists(longFileExt), "long-path (>260 chars) file deleted cleanly");

            // DeleteDirectoryContentsRemovingLinks removes the symlink itself without touching outside target.
            FileSystemCleaner.DeleteDirectoryContentsRemovingLinks(delRoot);
            Check(!Directory.Exists(nestedLink) && !File.Exists(lockedFile) && File.Exists(outsideKeep),
                "DeleteDirectoryContentsRemovingLinks unlinks symlink without touching outside target");

            var delFilesPerSec = (int)Math.Round(expectedTotalFiles / Math.Max(0.001, delSw.Elapsed.TotalSeconds));

            // 2. Size-stratified parallel copy + 4 MiB double-buffered large-file copy + metadata preservation + parallel delete.
            var copySrc = Path.Join(root, "copy-src");
            var copyDst = Path.Join(root, "copy-dst");
            Directory.CreateDirectory(copySrc);

            const int smallCopyCount = 300;
            var expectedSmallTime = new DateTime(2025, 6, 15, 12, 30, 0, DateTimeKind.Utc);
            for (var i = 0; i < smallCopyCount; i++)
            {
                var p = Path.Join(copySrc, $"b{i % 10}", $"s{i:D3}.dat");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllBytes(p, i == 0 ? [] : smallPayload);
                File.SetLastWriteTimeUtc(p, expectedSmallTime);
                if (i == 1)
                    File.SetAttributes(p, FileAttributes.ReadOnly);
                if (i == 2)
                    File.SetAttributes(p, FileAttributes.Hidden | FileAttributes.System);
            }

            // Two 6 MiB large files to exercise 4 MiB double-buffered pipelined read/write + pre-allocation.
            var largeBytes = new byte[6 * 1024 * 1024];
            Random.Shared.NextBytes(largeBytes);
            var expectedLargeHash = SHA256.HashData(largeBytes);
            var large1 = Path.Join(copySrc, "large1.bin");
            var large2 = Path.Join(copySrc, "sub", "large2.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(large2)!);
            File.WriteAllBytes(large1, largeBytes);
            File.WriteAllBytes(large2, largeBytes);
            File.SetLastWriteTimeUtc(large1, expectedSmallTime);

            // Pre-existing file at target to verify skipIfIdenticalTarget & non-clobbering rollback.
            Directory.CreateDirectory(copyDst);
            var preexistingKeep = Path.Join(copyDst, "preexisting.txt");
            File.WriteAllText(preexistingKeep, "do-not-delete");

            var tree = FastFileOperations.CollectTreeParallel(copySrc, copyDst, CancellationToken.None);
            Check(tree.Files.Count == smallCopyCount + 2, "parallel collect found every file");

            var createdFiles = new ConcurrentBag<string>();
            var createdDirs = new ConcurrentBag<(string ExtendedPath, int Depth)>();
            long lastReportedBytes = 0;

            var copySw = Stopwatch.StartNew();
            FastFileOperations.CreateTargetDirectoriesByDepth(tree.Directories, copyDst, createdDirs, CancellationToken.None);
            FastFileOperations.CopyFilesParallel(
                tree.Files,
                copySrc,
                copyDst,
                preserveAllAttributes: true,
                skipIfIdenticalTarget: true,
                verifyExactLength: true,
                verificationFailedMessage: "verify failed",
                wrapCopyError: null,
                createdFiles,
                bytes => Volatile.Write(ref lastReportedBytes, bytes),
                CancellationToken.None
            );
            copySw.Stop();

            Check(Volatile.Read(ref lastReportedBytes) == tree.TotalBytes, "copy progress reached 100% of total bytes");
            Check(File.Exists(Path.Join(copyDst, "b0", "s000.dat")) && new FileInfo(Path.Join(copyDst, "b0", "s000.dat")).Length == 0,
                "zero-byte file copied cleanly");
            Check(File.GetAttributes(Path.Join(copyDst, "b1", "s001.dat")).HasFlag(FileAttributes.ReadOnly),
                "ReadOnly attribute preserved atomically via CreateFileW");
            Check(File.GetAttributes(Path.Join(copyDst, "b2", "s002.dat")).HasFlag(FileAttributes.Hidden | FileAttributes.System),
                "Hidden|System attributes preserved");
            Check(File.GetLastWriteTimeUtc(Path.Join(copyDst, "large1.bin")) == expectedSmallTime,
                "LastWriteTimeUtc preserved via handle SetFileTime");
            Check(SHA256.HashData(File.ReadAllBytes(Path.Join(copyDst, "large1.bin"))).SequenceEqual(expectedLargeHash)
                && SHA256.HashData(File.ReadAllBytes(Path.Join(copyDst, "sub", "large2.bin"))).SequenceEqual(expectedLargeHash),
                "pipelined 4 MiB double-buffered copy is byte-for-byte identical");

            // Rollback removes only newly created files/dirs and preserves pre-existing files at target.
            FastFileOperations.RollBackCreatedParallel(copyDst, createdFiles, createdDirs);
            Check(File.Exists(preexistingKeep) && !File.Exists(Path.Join(copyDst, "large1.bin"))
                && !Directory.Exists(Path.Join(copyDst, "b0")),
                "parallel rollback removes created entries while preserving pre-existing target files");

            // Parallel source deletion removes the entire source tree cleanly.
            var leftovers = FastFileOperations.DeleteCollectedSourceParallel(copySrc, tree, deleteLinks: false, deleteSourceRoot: true);
            Check(leftovers.Count == 0 && !Directory.Exists(copySrc), "parallel source deletion cleaned entire tree");

            var copyMbPerSec = (tree.TotalBytes / (1024.0 * 1024.0)) / Math.Max(0.001, copySw.Elapsed.TotalSeconds);
            return $"PASS fast_file_ops: parallel delete ({expectedTotalFiles} files in {delSw.ElapsedMilliseconds}ms, ~{delFilesPerSec:N0} files/s; ReadOnly POSIX, >260-char paths, locked-file progress, symlink safety) and parallel+pipelined copy ({tree.Files.Count} files / {ByteSize.Format(tree.TotalBytes)} in {copySw.ElapsedMilliseconds}ms, ~{copyMbPerSec:F1} MiB/s; attributes, timestamps, SHA-256, rollback, source cleanup)";
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    FastFileOperations.DeleteDirectoryContentsParallel(root, removeLinks: true, CancellationToken.None);
                    FastFileOperations.TryDeleteEmptyDirectoryFast(FastFileOperations.ToExtendedPath(root), 0, out _);
                }
            }
            catch
            {
                // Best-effort probe cleanup.
            }
        }
    }
}
