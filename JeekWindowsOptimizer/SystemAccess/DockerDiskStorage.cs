using System.Buffers;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Text.Json.Nodes;
using Jeek.Avalonia.Localization;
using JeekTools;

namespace JeekWindowsOptimizer;

/// <summary>Offline relocation of Docker's managed WSL VHD. Docker keeps its configured path.</summary>
internal static class DockerDiskStorage
{
    internal const string DiskName = "docker_data.vhdx";
    internal readonly record struct ProgressUpdate(Func<string> Text, double? Percent, long? TransferredBytes = null);

    internal static string? Discover()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new List<string> { Path.Combine(local, "Docker", "wsl") };
        var settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Docker");
        var file = new[] { "settings-store.json", "settings.json" }.Select(n => Path.Combine(settings, n)).FirstOrDefault(File.Exists);
        if (file is not null)
        {
            // Only read the path whitelist. Never return or log Docker settings (which can contain secrets).
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject json)
                    foreach (var key in new[] { "dataFolder", "DataFolder", "customWslDistroDir", "CustomWslDistroDir" })
                        if (json[key] is JsonValue value && value.TryGetValue<string>(out var path)
                            && !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                            roots.Insert(0, path);
            }
            catch (System.Text.Json.JsonException) { }
        }
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var directory in new[] { Path.Combine(root, "disk"), Path.Combine(root, "data"), root })
                if (File.Exists(Path.Combine(directory, DiskName))
                    || File.Exists(Path.Combine(directory + ".jeek-backup", DiskName)))
                    return WslStorage.Normalize(directory);
        return null;
    }

    internal static string Resolve(string anchor) => JunctionPoint.Exists(anchor)
        ? WslStorage.Normalize(JunctionPoint.GetTarget(anchor)) : WslStorage.Normalize(anchor);

    internal static long Measure(string source)
    {
        if (!FileSystemCleaner.IsPlainDirectoryPath(source))
            throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));
        var entries = new DirectoryInfo(source).GetFileSystemInfos();
        if (entries.Length != 1 || entries[0] is not FileInfo file
            || !file.Name.Equals(DiskName, StringComparison.OrdinalIgnoreCase)
            || (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Encrypted)) != 0)
            throw new IOException(Localizer.Get("DockerMigrationLayoutUnsupported"));
        return file.Length;
    }

    internal static void Validate(string anchor, string expectedSource, string target, bool restore)
    {
        var source = Resolve(anchor);
        if (!source.Equals(expectedSource, StringComparison.OrdinalIgnoreCase))
            throw new IOException(Localizer.Get("DiskSpaceQueuedSourceChanged"));
        if (!FileSystemCleaner.IsPlainDirectoryPath(Path.GetDirectoryName(anchor)!)
            || Directory.Exists(anchor + ".jeek-backup") || File.Exists(anchor + ".jeek-backup"))
            throw new IOException(string.Format(Localizer.Get("DockerMigrationRecoveryRequired"), anchor + ".jeek-backup"));
        var bytes = Measure(source);
        // On restore the destination is occupied by our existing junction. Copy to a fresh sibling first.
        if (restore)
        {
            if (!JunctionPoint.Exists(anchor) || !target.Equals(anchor, StringComparison.OrdinalIgnoreCase))
                throw new IOException(Localizer.Get("VirtualDiskMigrationInvalidPath"));
            WslStorage.ValidateTarget(source, anchor + ".jeek-restore", bytes);
        }
        else WslStorage.ValidateTarget(source, target, bytes);
    }

    private const int StreamBufferSize = 4 * 1024 * 1024;

    internal static async Task MoveAsync(string anchor, string expectedSource, string target, bool restore,
        Action ensureStopped, IProgress<ProgressUpdate>? progress, CancellationToken ct, Action? beforeSwitch = null,
        Action? afterAnchorMoved = null)
    {
        ensureStopped();
        Validate(anchor, expectedSource, target, restore);
        var source = Resolve(anchor);
        var destination = restore ? anchor + ".jeek-restore" : target;
        var disk = Path.Combine(source, DiskName);
        var copy = Path.Combine(destination, DiskName);
        var backup = anchor + ".jeek-backup";
        var prepared = anchor + ".jeek-link-" + Guid.NewGuid().ToString("N");
        var oldWasLink = JunctionPoint.Exists(anchor);
        var switched = false;
        var movedAnchor = false;
        var createdDestination = false;
        var createdCopy = false;
        var directorySecurity = new DirectoryInfo(source).GetAccessControl(AccessControlSections.Access);
        var diskSecurity = new FileInfo(disk).GetAccessControl(AccessControlSections.Access);
        // A data-drive root may grant other accounts access. Preserve the original effective DACL.
        directorySecurity.SetAccessRuleProtection(true, true);
        diskSecurity.SetAccessRuleProtection(true, true);
        try
        {
            // Deny readers/writers while permitting our own rename/delete at commit.
            await using var input = new FileStream(disk, FileMode.Open, FileAccess.Read, FileShare.Delete, StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            ensureStopped();
            // Atomically claim a new destination; CreateDirectory alone also succeeds on existing paths.
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var claim = destination + ".jeek-claim-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(claim);
            try { Directory.Move(claim, destination); }
            finally { if (Directory.Exists(claim)) Directory.Delete(claim); }
            createdDestination = true;
            new DirectoryInfo(destination).SetAccessControl(directorySecurity);
            await using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Delete, StreamBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                createdCopy = true;
                // Pre-allocate contiguous extents on NTFS before streaming data.
                output.SetLength(input.Length);
                progress?.Report(new ProgressUpdate(() => Localizer.Get("DockerMigrationCopying"), 0));
                var originalHash = await CopyAndHashSourceAsync(input, output, progress, ct);
                output.Flush(true);
                progress?.Report(new ProgressUpdate(() => Localizer.Get("DockerMigrationVerifying"), 60));
                output.Position = 0;
                var copyHash = await ComputeSha256PipelinedAsync(output, 60, 38, progress, ct);
                if (!originalHash.SequenceEqual(copyHash))
                    throw new IOException(Localizer.Get("VirtualDiskMigrationVerificationFailed"));
                ct.ThrowIfCancellationRequested();
                ensureStopped();
                if (Measure(source) != input.Length || !Resolve(anchor).Equals(source, StringComparison.OrdinalIgnoreCase))
                    throw new IOException(Localizer.Get("DiskSpaceQueuedSourceChanged"));
                beforeSwitch?.Invoke();
                if (!restore) JunctionPoint.Create(prepared, destination, false);
                // Windows cannot rename a directory while a descendant has an open handle,
                // even with FILE_SHARE_DELETE. Release only after flush and byte verification.
                await input.DisposeAsync();
                await output.DisposeAsync();
                new FileInfo(copy).SetAccessControl(diskSecurity);
                ensureStopped();
                Directory.Move(anchor, backup);
                movedAnchor = true;
                try
                {
                    afterAnchorMoved?.Invoke();
                    Directory.Move(restore ? destination : prepared, anchor);
                    switched = true;
                }
                catch
                {
                    Directory.Move(backup, anchor);
                    movedAnchor = false;
                    throw;
                }
            }
            // Delete only the verified source disk, never recursively delete a discovered directory.
            File.Delete(Path.Combine(oldWasLink ? source : backup, DiskName));
            if (oldWasLink)
            {
                Directory.Delete(source);
                JunctionPoint.Delete(backup);
            }
            else Directory.Delete(backup);
        }
        catch (Exception ex) when (switched)
        {
            // New storage is authoritative. Never roll it back after it can have been opened by Docker.
            throw new IOException(string.Format(Localizer.Get("DockerMigrationCleanupRequired"), source, backup), ex);
        }
        finally
        {
            if (JunctionPoint.Exists(prepared)) JunctionPoint.Delete(prepared);
            if (!switched && !movedAnchor && createdDestination)
            {
                if (createdCopy && File.Exists(copy)) File.Delete(copy);
                if (Directory.Exists(destination)) Directory.Delete(destination);
            }
        }
    }

    /// <summary>
    ///     Double-buffered 4 MiB pipelined copy that simultaneously reads the next chunk from
    ///     <paramref name="input" />, writes the current chunk to <paramref name="output" />, and
    ///     computes the source SHA-256 hash on the fly—eliminating a second full read of the source disk.
    /// </summary>
    private static async Task<byte[]> CopyAndHashSourceAsync(
        FileStream input,
        FileStream output,
        IProgress<ProgressUpdate>? progress,
        CancellationToken ct
    )
    {
        var total = input.Length;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bufA = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        var bufB = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            long copied = 0;
            var lastTick = Environment.TickCount64;
            var currentRead = await input.ReadAsync(bufA.AsMemory(0, StreamBufferSize), ct);
            var activeBuf = bufA;
            var nextBuf = bufB;

            while (currentRead > 0)
            {
                var writeTask = output.WriteAsync(activeBuf.AsMemory(0, currentRead), ct).AsTask();
                var nextReadTask = input.ReadAsync(nextBuf.AsMemory(0, StreamBufferSize), ct).AsTask();

                // Hash current chunk on CPU while both disk write and next disk read are in flight.
                hasher.AppendData(activeBuf, 0, currentRead);

                await Task.WhenAll(writeTask, nextReadTask);
                copied += currentRead;

                if (progress is not null && total > 0)
                {
                    var now = Environment.TickCount64;
                    if (copied >= total || now - lastTick >= 100)
                    {
                        lastTick = now;
                        var percent = Math.Clamp(copied * 60.0 / total, 0, 60);
                        var copiedSnapshot = copied;
                        var copyPct = (int)Math.Round(Math.Clamp(copied * 100.0 / total, 0, 100));
                        progress.Report(new ProgressUpdate(
                            () => string.Format(
                                Localizer.Get("DockerMigrationCopyingProgress"),
                                ByteSize.Format(copiedSnapshot),
                                ByteSize.Format(total),
                                copyPct
                            ),
                            percent,
                            copied
                        ));
                    }
                }

                (activeBuf, nextBuf) = (nextBuf, activeBuf);
                currentRead = nextReadTask.Result;
            }

            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }

    private static async Task<byte[]> ComputeSha256PipelinedAsync(
        FileStream stream,
        double basePercent,
        double spanPercent,
        IProgress<ProgressUpdate>? progress,
        CancellationToken ct
    )
    {
        var total = stream.Length;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bufA = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        var bufB = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            long verified = 0;
            var lastTick = Environment.TickCount64;
            var currentRead = await stream.ReadAsync(bufA.AsMemory(0, StreamBufferSize), ct);
            var activeBuf = bufA;
            var nextBuf = bufB;

            while (currentRead > 0)
            {
                var nextReadTask = stream.ReadAsync(nextBuf.AsMemory(0, StreamBufferSize), ct).AsTask();
                hasher.AppendData(activeBuf, 0, currentRead);
                var nextRead = await nextReadTask;
                verified += currentRead;

                if (progress is not null && total > 0)
                {
                    var now = Environment.TickCount64;
                    if (verified >= total || now - lastTick >= 100)
                    {
                        lastTick = now;
                        var percent = Math.Clamp(basePercent + verified * spanPercent / total, 0, basePercent + spanPercent);
                        var verifyPct = spanPercent > 0
                            ? (int)Math.Round(Math.Clamp((percent - basePercent) * 100.0 / spanPercent, 0, 100))
                            : 100;
                        progress.Report(new ProgressUpdate(
                            () => string.Format(Localizer.Get("DockerMigrationVerifyingProgress"), verifyPct),
                            percent
                        ));
                    }
                }

                (activeBuf, nextBuf) = (nextBuf, activeBuf);
                currentRead = nextRead;
            }

            return hasher.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }
}
