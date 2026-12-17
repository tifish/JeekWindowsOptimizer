using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     High-speed NTFS volume size index built by reading <c>$MFT</c> directly from the volume
///     (<c>\\.\X:</c>) using <c>$MFT</c>'s <c>$BITMAP</c> to skip free records and parallel
///     unbuffered reads (<c>FILE_FLAG_NO_BUFFERING</c>) across worker threads.
///     Callers fall back to <see cref="FileSystemCleaner" /> whenever direct volume access is
///     unavailable or the volume is not NTFS.
/// </summary>
public static class NtfsMftScanner
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FsctlGetNtfsVolumeData = 0x00090064;

    private const uint FileRecordMagic = 0x454C4946; // "FILE"
    private const ushort RecordFlagInUse = 0x0001;
    private const ushort RecordFlagDirectory = 0x0002;

    private const uint AttrStandardInformation = 0x10;
    private const uint AttrAttributeList = 0x20;
    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrBitmap = 0xB0;
    private const uint AttrReparsePoint = 0xC0;
    private const uint AttrEndMarker = 0xFFFFFFFF;

    private const uint FileAttrReparsePoint = 0x00000400;
    private const uint FileAttrOffline = 0x00001000;
    private const uint FileAttrRecallOnOpen = 0x00040000;
    private const uint FileAttrRecallOnDataAccess = 0x00400000;
    private const uint FileNameFlagDirectory = 0x10000000;
    private const uint ReparseTagNameSurrogateBit = 0x20000000;
    private const uint ReparseTagWof = 0x80000017;

    private const int RootDirectoryFrn = 5;
    private const int WorkerChunkBytes = 1 * 1024 * 1024; // 1 MiB aligned read chunk per work item
    private const int MaxWorkerThreads = 4;

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(NtfsMftScanner));
    private static readonly AsyncLocal<NtfsScanScope?> ActiveScope = new();

    /// <summary>Opens an ambient per-volume MFT cache for a disk-space scan pass.</summary>
    public static NtfsScanScope BeginScanScope()
    {
        var previous = ActiveScope.Value;
        var scope = new NtfsScanScope(previous);
        ActiveScope.Value = scope;
        return scope;
    }

    internal static void RestoreScope(NtfsScanScope? previous) => ActiveScope.Value = previous;

    public static bool TryGetDirectorySizeFromActiveScope(
        string directoryPath,
        out long sizeBytes,
        bool excludeExternalHardlinks = false,
        CancellationToken cancellationToken = default
    )
    {
        sizeBytes = 0;
        var scope = ActiveScope.Value;
        if (scope is null || string.IsNullOrWhiteSpace(directoryPath))
            return false;

        var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
        if (string.IsNullOrEmpty(root))
            return false;

        var snapshot = scope.GetOrScanVolume(root, cancellationToken);
        return snapshot is not null
            && snapshot.TryGetDirectorySize(directoryPath, out sizeBytes, excludeExternalHardlinks);
    }

    public static bool TryGetDirectoriesSizeFromActiveScope(
        IReadOnlyList<string> directoryPaths,
        out long sizeBytes,
        bool excludeExternalHardlinks = false,
        CancellationToken cancellationToken = default
    )
    {
        sizeBytes = 0;
        var scope = ActiveScope.Value;
        if (scope is null || directoryPaths.Count == 0)
            return false;

        var firstRoot = Path.GetPathRoot(Path.GetFullPath(directoryPaths[0]));
        if (string.IsNullOrEmpty(firstRoot))
            return false;

        for (var i = 1; i < directoryPaths.Count; i++)
        {
            var r = Path.GetPathRoot(Path.GetFullPath(directoryPaths[i]));
            if (!string.Equals(r, firstRoot, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var snapshot = scope.GetOrScanVolume(firstRoot, cancellationToken);
        return snapshot is not null
            && snapshot.TryGetDirectoriesSize(directoryPaths, out sizeBytes, excludeExternalHardlinks);
    }

    /// <summary>
    ///     Reads and indexes <c>$MFT</c> for an NTFS volume (e.g. <c>C:\</c>).
    ///     Returns <c>null</c> if the volume is not NTFS or direct read is unavailable.
    /// </summary>
    public static NtfsVolumeSnapshot? TryScanVolume(
        string volumeRoot,
        CancellationToken cancellationToken = default,
        Action<int, int>? onChunkProgress = null
    )
    {
        var normalizedRoot = NormalizeVolumeRoot(volumeRoot);
        if (normalizedRoot is null)
            return null;

        try
        {
            var drive = new DriveInfo(normalizedRoot);
            if (!drive.IsReady || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return null;
        }
        catch
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        var devicePath = $@"\\.\{normalizedRoot[0]}:";
        using var metaHandle = OpenVolume(devicePath, FileFlagSequentialScan);
        if (metaHandle.IsInvalid)
        {
            Log.ZLogWarning($"Could not open NTFS volume {devicePath} for MFT scan (GLE={Marshal.GetLastWin32Error()}).");
            return null;
        }

        try
        {
            if (!TryGetVolumeData(metaHandle, out var volData))
            {
                Log.ZLogWarning($"FSCTL_GET_NTFS_VOLUME_DATA failed on {devicePath} (GLE={Marshal.GetLastWin32Error()}).");
                return null;
            }

            var recordSize = (int)volData.BytesPerFileRecordSegment;
            var clusterSize = (int)volData.BytesPerCluster;
            var sectorSize = (int)volData.BytesPerSector;
            if (recordSize < 512 || (recordSize & (recordSize - 1)) != 0 || clusterSize < sectorSize || volData.MftValidDataLength <= 0)
                return null;

            var (runs, bitmap) = ReadMftLayoutAndBitmap(metaHandle, volData);
            if (runs.Count == 0)
            {
                Log.ZLogWarning($"Could not decode $MFT data runs on {devicePath}.");
                return null;
            }

            var totalRecordsLong = volData.MftValidDataLength / recordSize;
            if (totalRecordsLong <= RootDirectoryFrn || totalRecordsLong > 50_000_000)
                return null;

            var recordCount = (int)totalRecordsLong;
            var chunkAligned = Math.Max(clusterSize, (WorkerChunkBytes / clusterSize) * clusterSize);
            if (chunkAligned % recordSize != 0)
                chunkAligned = ((chunkAligned + recordSize - 1) / recordSize) * recordSize;

            var chunks = BuildReadChunks(runs, volData.MftValidDataLength, recordCount, recordSize, clusterSize, chunkAligned, bitmap);
            var builder = new MftIndexBuilder(recordCount, recordSize);
            var workerCount = Math.Clamp(Environment.ProcessorCount / 2, 1, MaxWorkerThreads);
            workerCount = Math.Min(workerCount, Math.Max(1, chunks.Count));

            if (chunks.Count > 0)
            {
                var nextChunk = -1;
                var completedChunks = 0;
                var totalChunks = chunks.Count;
                var lastProgressTick = Environment.TickCount64;
                var workerResults = new MftIndexBuilder.WorkerLocalState[workerCount];
                Exception? workerError = null;

                Parallel.For(
                    0,
                    workerCount,
                    new ParallelOptions { MaxDegreeOfParallelism = workerCount, CancellationToken = cancellationToken },
                    workerIdx =>
                    {
                        var local = new MftIndexBuilder.WorkerLocalState();
                        workerResults[workerIdx] = local;
                        using var h = OpenVolume(devicePath, FileFlagNoBuffering);
                        if (h.IsInvalid)
                            throw new IOException($"Failed to open {devicePath} for parallel read (GLE={Marshal.GetLastWin32Error()}).");

                        var align = (nuint)Math.Max(4096, sectorSize);
                        unsafe
                        {
                            var rawPtr = NativeMemory.AlignedAlloc((nuint)chunkAligned, align);
                            try
                            {
                                var chunkSpan = new Span<byte>(rawPtr, chunkAligned);
                                while (true)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var idx = Interlocked.Increment(ref nextChunk);
                                    if (idx >= chunks.Count)
                                        break;

                                    var chunk = chunks[idx];
                                    var alignedRead = ((chunk.ByteLength + sectorSize - 1) / sectorSize) * sectorSize;
                                    if (alignedRead > chunkAligned)
                                        alignedRead = chunkAligned;

                                    var read = ReadAtRaw(h, chunk.DiskOffset, rawPtr, alignedRead);
                                    if (read < recordSize)
                                        continue;

                                    var usable = Math.Min(read, chunk.ByteLength);
                                    var count = Math.Min(usable / recordSize, recordCount - chunk.StartFrn);
                                    ParseChunkWithBitmap(builder, local, chunkSpan, chunk.StartFrn, count, recordSize, bitmap);

                                    var done = Interlocked.Increment(ref completedChunks);
                                    if (onChunkProgress is not null)
                                    {
                                        var now = Environment.TickCount64;
                                        var prev = Volatile.Read(ref lastProgressTick);
                                        if (done == totalChunks || (now - prev >= 120 && Interlocked.CompareExchange(ref lastProgressTick, now, prev) == prev))
                                            onChunkProgress(done, totalChunks);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                Interlocked.CompareExchange(ref workerError, ex, null);
                                throw;
                            }
                            finally
                            {
                                NativeMemory.AlignedFree(rawPtr);
                            }
                        }
                    }
                );

                if (workerError is not null)
                    throw workerError;

                builder.MergeWorkers(workerResults);
            }

            var snapshot = builder.Build(normalizedRoot, sw.ElapsedMilliseconds);
            Log.ZLogInformation(
                $"NTFS MFT scan on {normalizedRoot} indexed {snapshot.FileCount:N0} files and {snapshot.DirectoryCount:N0} dirs ({snapshot.HardlinkCount:N0} hardlinks; {chunks.Count} chunks) in {snapshot.ScanMilliseconds} ms."
            );
            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"NTFS MFT scan failed on {devicePath}; falling back to Win32 enumeration.");
            return null;
        }
    }

    private readonly record struct MftReadChunk(long DiskOffset, int StartFrn, int ByteLength);

    private static List<MftReadChunk> BuildReadChunks(
        List<MftRun> runs,
        long mftValidDataLength,
        int recordCount,
        int recordSize,
        int clusterSize,
        int chunkSizeBytes,
        byte[]? bitmap
    )
    {
        var chunks = new List<MftReadChunk>(Math.Max(64, (int)(mftValidDataLength / chunkSizeBytes) + 1));
        long remainingMftBytes = mftValidDataLength;
        var currentFrn = 0;

        foreach (var run in runs)
        {
            if (remainingMftBytes <= 0 || currentFrn >= recordCount)
                break;

            var runTotalBytes = checked(run.ClusterCount * clusterSize);
            var bytesToProcess = Math.Min(runTotalBytes, remainingMftBytes);
            if (run.StartLcn < 0)
            {
                currentFrn += (int)(bytesToProcess / recordSize);
                remainingMftBytes -= bytesToProcess;
                continue;
            }

            var diskOffset = checked(run.StartLcn * clusterSize);
            long runOffset = 0;
            while (runOffset < bytesToProcess && currentFrn < recordCount)
            {
                var len = (int)Math.Min(chunkSizeBytes, bytesToProcess - runOffset);
                var recInChunk = Math.Min(len / recordSize, recordCount - currentFrn);
                var exactLen = recInChunk * recordSize;
                if (recInChunk <= 0)
                    break;

                if (bitmap is null || RangeHasAnySetBit(bitmap, currentFrn, recInChunk))
                    chunks.Add(new MftReadChunk(diskOffset + runOffset, currentFrn, exactLen));

                currentFrn += recInChunk;
                runOffset += exactLen;
                remainingMftBytes -= exactLen;
            }
        }

        return chunks;
    }

    private static bool RangeHasAnySetBit(byte[] bitmap, int startBit, int bitCount)
    {
        var endBit = startBit + bitCount;
        var maxBits = bitmap.Length * 8;
        if (startBit >= maxBits)
            return true; // Beyond bitmap: conservatively scan.
        if (endBit > maxBits)
            return true;

        var startByte = startBit >> 3;
        var endByte = (endBit - 1) >> 3;
        if (startByte == endByte)
        {
            var mask = (byte)(((1 << bitCount) - 1) << (startBit & 7));
            return (bitmap[startByte] & mask) != 0;
        }

        var firstMask = (byte)(0xFF << (startBit & 7));
        if ((bitmap[startByte] & firstMask) != 0)
            return true;

        var lastBitCount = ((endBit - 1) & 7) + 1;
        var lastMask = (byte)((1 << lastBitCount) - 1);
        if ((bitmap[endByte] & lastMask) != 0)
            return true;

        var i = startByte + 1;
        while (i + 8 <= endByte)
        {
            if (MemoryMarshal.Read<ulong>(bitmap.AsSpan(i, 8)) != 0)
                return true;
            i += 8;
        }
        while (i < endByte)
        {
            if (bitmap[i] != 0)
                return true;
            i++;
        }
        return false;
    }

    private static void ParseChunkWithBitmap(
        MftIndexBuilder builder,
        MftIndexBuilder.WorkerLocalState local,
        Span<byte> chunkSpan,
        int startFrn,
        int recordCountInChunk,
        int recordSize,
        byte[]? bitmap
    )
    {
        if (bitmap is null)
        {
            for (var i = 0; i < recordCountInChunk; i++)
                builder.ParseRecord(chunkSpan.Slice(i * recordSize, recordSize), startFrn + i, local);
            return;
        }

        var maxBitmapBits = bitmap.Length * 8;
        var iRec = 0;
        while (iRec < recordCountInChunk)
        {
            var frn = startFrn + iRec;
            if (frn >= maxBitmapBits)
            {
                builder.ParseRecord(chunkSpan.Slice(iRec * recordSize, recordSize), frn, local);
                iRec++;
                continue;
            }

            if ((frn & 63) == 0 && iRec + 64 <= recordCountInChunk && frn + 64 <= maxBitmapBits)
            {
                var word = MemoryMarshal.Read<ulong>(bitmap.AsSpan(frn >> 3, 8));
                while (word != 0)
                {
                    var bit = BitOperations.TrailingZeroCount(word);
                    var offset = iRec + bit;
                    builder.ParseRecord(chunkSpan.Slice(offset * recordSize, recordSize), frn + bit, local);
                    word &= word - 1;
                }
                iRec += 64;
                continue;
            }

            if ((bitmap[frn >> 3] & (1 << (frn & 7))) != 0)
                builder.ParseRecord(chunkSpan.Slice(iRec * recordSize, recordSize), frn, local);
            iRec++;
        }
    }

    internal static string? NormalizeVolumeRoot(string volumeRoot)
    {
        if (string.IsNullOrWhiteSpace(volumeRoot))
            return null;
        var trimmed = volumeRoot.Trim();
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        return null;
    }

    private static SafeFileHandle OpenVolume(string devicePath, uint flags) =>
        CreateFileW(
            devicePath,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            flags,
            IntPtr.Zero
        );

    private static bool TryGetVolumeData(SafeFileHandle handle, out NtfsVolumeDataBuffer data)
    {
        data = default;
        var size = Marshal.SizeOf<NtfsVolumeDataBuffer>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(handle, FsctlGetNtfsVolumeData, IntPtr.Zero, 0, buffer, (uint)size, out _, IntPtr.Zero))
                return false;
            data = Marshal.PtrToStructure<NtfsVolumeDataBuffer>(buffer);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static unsafe int ReadAtRaw(SafeFileHandle handle, long offset, void* buffer, int count)
    {
        if (!SetFilePointerEx(handle, offset, out _, 0))
            return 0;
        var total = 0;
        while (total < count)
        {
            if (!ReadFile(handle, (byte*)buffer + total, (uint)(count - total), out var read, IntPtr.Zero) || read == 0)
                break;
            total += (int)read;
        }
        return total;
    }

    private static unsafe int ReadAt(SafeFileHandle handle, long offset, byte[] buffer, int count)
    {
        fixed (byte* ptr = buffer)
            return ReadAtRaw(handle, offset, ptr, count);
    }

    private static (List<MftRun> DataRuns, byte[]? Bitmap) ReadMftLayoutAndBitmap(
        SafeFileHandle handle,
        NtfsVolumeDataBuffer volData
    )
    {
        var recordSize = (int)volData.BytesPerFileRecordSegment;
        var clusterSize = (int)volData.BytesPerCluster;
        var sectorSize = (int)volData.BytesPerSector;
        var readUnit = Math.Max(clusterSize, Math.Max(recordSize, sectorSize));
        var mft0Buf = new byte[readUnit];

        if (ReadAt(handle, checked(volData.MftStartLcn * clusterSize), mft0Buf, readUnit) < recordSize)
            return ([], null);

        var rec0 = mft0Buf.AsSpan(0, recordSize);
        if (!ValidateAndFixupRecord(rec0))
            return ([], null);

        var dataSegments = new SortedDictionary<long, List<MftRun>>();
        var bmpSegments = new SortedDictionary<long, List<MftRun>>();
        long bmpSize = 0;
        byte[]? residentBitmap = null;
        var extFrns = new HashSet<long>();

        ExtractMftRecordAttrs(rec0, handle, clusterSize, sectorSize, dataSegments, bmpSegments, ref bmpSize, ref residentBitmap, extFrns);

        if (extFrns.Count > 0)
        {
            var resolvedExt = new HashSet<long>();
            var extBuf = new byte[readUnit];
            bool progress;
            do
            {
                progress = false;
                var currentRuns = FlattenSegments(dataSegments);
                foreach (var extFrn in extFrns.ToList())
                {
                    if (!resolvedExt.Add(extFrn))
                        continue;

                    if (!TryMapFrnToDiskOffset(extFrn, recordSize, clusterSize, currentRuns, out var offset))
                    {
                        resolvedExt.Remove(extFrn);
                        continue;
                    }

                    var alignedOffset = (offset / sectorSize) * sectorSize;
                    var delta = (int)(offset - alignedOffset);
                    var need = ((delta + recordSize + sectorSize - 1) / sectorSize) * sectorSize;
                    if (extBuf.Length < need)
                        extBuf = new byte[need];

                    if (ReadAt(handle, alignedOffset, extBuf, need) < delta + recordSize)
                        continue;

                    var extRec = extBuf.AsSpan(delta, recordSize);
                    if (!ValidateAndFixupRecord(extRec))
                        continue;

                    ExtractUnnamedRuns(extRec, dataSegments, bmpSegments, ref bmpSize, ref residentBitmap);
                    progress = true;
                }
            } while (progress && resolvedExt.Count < extFrns.Count);
        }

        byte[]? bitmap = residentBitmap;
        if (bitmap is null && bmpSize > 0 && bmpSize <= 16 * 1024 * 1024 && bmpSegments.Count > 0)
            bitmap = ReadNonResidentBytes(handle, FlattenSegments(bmpSegments), (int)bmpSize, clusterSize, sectorSize);

        return (FlattenSegments(dataSegments), bitmap);
    }

    private static List<MftRun> FlattenSegments(SortedDictionary<long, List<MftRun>> segments)
    {
        var result = new List<MftRun>();
        foreach (var list in segments.Values)
            result.AddRange(list);
        return result;
    }

    private static bool TryMapFrnToDiskOffset(
        long frn,
        int recordSize,
        int clusterSize,
        List<MftRun> runs,
        out long diskOffset
    )
    {
        diskOffset = 0;
        var byteOffsetInMft = checked(frn * recordSize);
        long cursor = 0;
        foreach (var run in runs)
        {
            var runBytes = checked(run.ClusterCount * clusterSize);
            if (byteOffsetInMft >= cursor && byteOffsetInMft < cursor + runBytes)
            {
                if (run.StartLcn < 0)
                    return false;
                diskOffset = checked(run.StartLcn * clusterSize + (byteOffsetInMft - cursor));
                return true;
            }
            cursor += runBytes;
        }
        return false;
    }

    private static void ExtractMftRecordAttrs(
        ReadOnlySpan<byte> rec,
        SafeFileHandle handle,
        int clusterSize,
        int sectorSize,
        SortedDictionary<long, List<MftRun>> dataSegments,
        SortedDictionary<long, List<MftRun>> bmpSegments,
        ref long bmpSize,
        ref byte[]? residentBitmap,
        HashSet<long> extFrns
    )
    {
        ExtractUnnamedRuns(rec, dataSegments, bmpSegments, ref bmpSize, ref residentBitmap);

        var attrOff = (int)MemoryMarshal.Read<ushort>(rec.Slice(20, 2));
        while (attrOff + 16 <= rec.Length)
        {
            var attrType = MemoryMarshal.Read<uint>(rec.Slice(attrOff, 4));
            if (attrType == AttrEndMarker)
                break;
            var attrLen = MemoryMarshal.Read<uint>(rec.Slice(attrOff + 4, 4));
            if (attrLen < 16 || attrOff + attrLen > rec.Length)
                break;

            if (attrType == AttrAttributeList)
            {
                var nonResident = rec[attrOff + 8] != 0;
                if (!nonResident)
                {
                    var valLen = (int)MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                    var valOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 20, 2));
                    if (valOff + valLen <= attrLen)
                        ParseAttributeListForMft(rec.Slice(attrOff + valOff, valLen), extFrns);
                }
                else
                {
                    var dataSize = MemoryMarshal.Read<long>(rec.Slice(attrOff + 48, 8));
                    var runsOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 32, 2));
                    if (dataSize > 0 && dataSize <= 1024 * 1024 && runsOff < attrLen)
                    {
                        var listRuns = DecodeDataRuns(rec.Slice(attrOff + runsOff, (int)attrLen - runsOff));
                        var listBytes = ReadNonResidentBytes(handle, listRuns, (int)dataSize, clusterSize, sectorSize);
                        if (listBytes is not null)
                            ParseAttributeListForMft(listBytes, extFrns);
                    }
                }
            }

            attrOff += (int)attrLen;
        }
    }

    private static byte[]? ReadNonResidentBytes(
        SafeFileHandle handle,
        List<MftRun> runs,
        int totalBytes,
        int clusterSize,
        int sectorSize
    )
    {
        var result = new byte[totalBytes];
        var written = 0;
        var temp = new byte[Math.Max(clusterSize, sectorSize)];
        foreach (var run in runs)
        {
            if (written >= totalBytes)
                break;
            var runBytes = checked(run.ClusterCount * clusterSize);
            if (run.StartLcn < 0)
            {
                written = (int)Math.Min(totalBytes, written + runBytes);
                continue;
            }
            var baseOffset = checked(run.StartLcn * clusterSize);
            long runPos = 0;
            long rem = Math.Min(runBytes, totalBytes - written);
            while (rem > 0)
            {
                var chunk = (int)Math.Min(temp.Length, rem);
                var aligned = ((chunk + sectorSize - 1) / sectorSize) * sectorSize;
                if (aligned > temp.Length)
                    temp = new byte[aligned];
                var read = ReadAt(handle, baseOffset + runPos, temp, aligned);
                if (read < chunk)
                    return null;
                Buffer.BlockCopy(temp, 0, result, written, chunk);
                written += chunk;
                runPos += chunk;
                rem -= chunk;
            }
        }
        return result;
    }

    private static void ParseAttributeListForMft(ReadOnlySpan<byte> listSpan, HashSet<long> extFrns)
    {
        var pos = 0;
        while (pos + 26 <= listSpan.Length)
        {
            var type = MemoryMarshal.Read<uint>(listSpan.Slice(pos, 4));
            var entryLen = MemoryMarshal.Read<ushort>(listSpan.Slice(pos + 4, 2));
            if (entryLen < 26 || pos + entryLen > listSpan.Length)
                break;
            var nameLen = listSpan[pos + 6];
            if ((type == AttrData || type == AttrBitmap) && nameLen == 0)
            {
                var fileRef = MemoryMarshal.Read<ulong>(listSpan.Slice(pos + 16, 8));
                var frn = (long)(fileRef & 0x0000_FFFF_FFFF_FFFFUL);
                if (frn != 0)
                    extFrns.Add(frn);
            }
            pos += entryLen;
        }
    }

    private static void ExtractUnnamedRuns(
        ReadOnlySpan<byte> rec,
        SortedDictionary<long, List<MftRun>> dataSegments,
        SortedDictionary<long, List<MftRun>> bmpSegments,
        ref long bmpSize,
        ref byte[]? residentBitmap
    )
    {
        var attrOff = (int)MemoryMarshal.Read<ushort>(rec.Slice(20, 2));
        while (attrOff + 16 <= rec.Length)
        {
            var attrType = MemoryMarshal.Read<uint>(rec.Slice(attrOff, 4));
            if (attrType == AttrEndMarker)
                break;
            var attrLen = MemoryMarshal.Read<uint>(rec.Slice(attrOff + 4, 4));
            if (attrLen < 16 || attrOff + attrLen > rec.Length)
                break;

            var nonResident = rec[attrOff + 8] != 0;
            var nameLen = rec[attrOff + 9];
            if (nameLen == 0)
            {
                if (attrType == AttrData && nonResident && attrLen >= 64)
                {
                    var lowestVcn = MemoryMarshal.Read<long>(rec.Slice(attrOff + 16, 8));
                    var runsOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 32, 2));
                    if (runsOff < attrLen)
                    {
                        var runs = DecodeDataRuns(rec.Slice(attrOff + runsOff, (int)attrLen - runsOff));
                        if (runs.Count > 0)
                            dataSegments[lowestVcn] = runs;
                    }
                }
                else if (attrType == AttrBitmap)
                {
                    if (!nonResident)
                    {
                        var valLen = (int)MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                        var valOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 20, 2));
                        if (valOff + valLen <= attrLen)
                            residentBitmap = rec.Slice(attrOff + valOff, valLen).ToArray();
                    }
                    else if (attrLen >= 64)
                    {
                        var lowestVcn = MemoryMarshal.Read<long>(rec.Slice(attrOff + 16, 8));
                        if (lowestVcn == 0)
                            bmpSize = MemoryMarshal.Read<long>(rec.Slice(attrOff + 48, 8));
                        var runsOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 32, 2));
                        if (runsOff < attrLen)
                        {
                            var runs = DecodeDataRuns(rec.Slice(attrOff + runsOff, (int)attrLen - runsOff));
                            if (runs.Count > 0)
                                bmpSegments[lowestVcn] = runs;
                        }
                    }
                }
            }

            attrOff += (int)attrLen;
        }
    }

    internal static List<MftRun> DecodeDataRuns(ReadOnlySpan<byte> span)
    {
        var runs = new List<MftRun>();
        long currentLcn = 0;
        var pos = 0;
        while (pos < span.Length)
        {
            var header = span[pos++];
            if (header == 0)
                break;

            var lenSize = header & 0x0F;
            var offSize = (header >> 4) & 0x0F;
            if (lenSize == 0 || lenSize > 8 || offSize > 8 || pos + lenSize + offSize > span.Length)
                break;

            long clusterCount = 0;
            for (var i = 0; i < lenSize; i++)
                clusterCount |= (long)span[pos++] << (i * 8);

            if (offSize == 0)
            {
                runs.Add(new MftRun(-1, clusterCount));
            }
            else
            {
                long lcnDelta = 0;
                for (var i = 0; i < offSize; i++)
                    lcnDelta |= (long)span[pos++] << (i * 8);
                if (offSize < 8 && (span[pos - 1] & 0x80) != 0)
                    lcnDelta |= -1L << (offSize * 8);
                currentLcn += lcnDelta;
                runs.Add(new MftRun(currentLcn, clusterCount));
            }
        }
        return runs;
    }

    internal static bool ValidateAndFixupRecord(Span<byte> rec)
    {
        if (rec.Length < 48)
            return false;
        if (MemoryMarshal.Read<uint>(rec) != FileRecordMagic)
            return false;

        var usaOffset = MemoryMarshal.Read<ushort>(rec.Slice(4, 2));
        var usaCount = MemoryMarshal.Read<ushort>(rec.Slice(6, 2));
        if (usaCount < 2 || usaOffset + usaCount * 2 > rec.Length)
            return false;

        var sectorCount = usaCount - 1;
        var sectorStride = rec.Length / sectorCount;
        if (sectorStride < 512 || sectorStride * sectorCount != rec.Length)
            return false;

        var usn = MemoryMarshal.Read<ushort>(rec.Slice(usaOffset, 2));
        for (var i = 1; i <= sectorCount; i++)
        {
            var endOffset = i * sectorStride - 2;
            if (MemoryMarshal.Read<ushort>(rec.Slice(endOffset, 2)) != usn)
                return false;
            var original = MemoryMarshal.Read<ushort>(rec.Slice(usaOffset + i * 2, 2));
            MemoryMarshal.Write(rec.Slice(endOffset, 2), in original);
        }

        return true;
    }

    internal readonly record struct MftRun(long StartLcn, long ClusterCount);

    internal sealed class MftIndexBuilder(int recordCount, int recordSize)
    {
        private const ushort FlagInUse = 1 << 0;
        private const ushort FlagDirectory = 1 << 1;
        private const ushort FlagReparsePoint = 1 << 2;
        private const ushort FlagHasParent = 1 << 3;
        private const ushort FlagHasMultipleParents = 1 << 4;
        private const ushort FlagHasWin32DirName = 1 << 5;
        private const ushort FlagStdReparseAttr = 1 << 6;
        private const ushort FlagHasNonSurrogateReparse = 1 << 7;
        private const ushort FlagDehydratedCloud = 1 << 8;

        internal sealed class WorkerLocalState
        {
            public readonly List<(int Frn, string Name)> DirNames = [];
            public readonly List<(int Frn, int ParentFrn)> ExtraParents = [];
            public readonly List<(int Frn, uint ReparseTag)> ReparseTags = [];
            public readonly List<(int BaseFrn, ushort FlagsOr, long Size, bool HasSize)> ExtensionUpdates = [];
            public readonly List<(int BaseFrn, int ParentFrn, string? DirName, byte Ns, bool IsDir)> ExtensionNames = [];
        }

        private readonly ushort[] _flags = new ushort[recordCount];
        private readonly long[] _fileSizes = new long[recordCount];
        private readonly int[] _firstParent = new int[recordCount];
        private readonly Dictionary<int, string> _dirNames = new();
        private readonly Dictionary<int, uint> _reparseTags = new();
        private readonly Dictionary<int, List<int>> _hardlinkParents = new();
        private readonly WorkerLocalState _singleThreadLocal = new();

        public void ParseRecord(Span<byte> rec, int frn) => ParseRecord(rec, frn, _singleThreadLocal);

        public void ParseRecord(Span<byte> rec, int frn, WorkerLocalState local)
        {
            if (rec.Length != recordSize || !ValidateAndFixupRecord(rec))
                return;

            var recFlags = MemoryMarshal.Read<ushort>(rec.Slice(22, 2));
            if ((recFlags & RecordFlagInUse) == 0)
                return;

            var baseRef = MemoryMarshal.Read<ulong>(rec.Slice(32, 8));
            var baseFrnLong = (long)(baseRef & 0x0000_FFFF_FFFF_FFFFUL);
            var isExtension = baseFrnLong != 0;
            var targetFrn = isExtension ? (int)baseFrnLong : frn;
            if ((uint)targetFrn >= (uint)recordCount)
                return;

            var isDirectory = (recFlags & RecordFlagDirectory) != 0;
            ushort baseFlags = isExtension ? (ushort)0 : (ushort)(FlagInUse | (isDirectory ? FlagDirectory : 0));
            long extSize = 0;
            var extHasSize = false;
            var baseHasParent = false;
            var baseFirstParent = 0;
            var baseHasWin32Name = false;
            string? baseDirName = null;
            uint parsedReparseTag = 0;

            var attrOff = (int)MemoryMarshal.Read<ushort>(rec.Slice(20, 2));
            while (attrOff + 16 <= rec.Length)
            {
                var attrType = MemoryMarshal.Read<uint>(rec.Slice(attrOff, 4));
                if (attrType == AttrEndMarker)
                    break;
                var attrLen = MemoryMarshal.Read<uint>(rec.Slice(attrOff + 4, 4));
                if (attrLen < 16 || attrOff + attrLen > rec.Length)
                    break;

                var nonResident = rec[attrOff + 8] != 0;
                var nameLen = rec[attrOff + 9];

                switch (attrType)
                {
                    case AttrStandardInformation when !nonResident:
                    {
                        var valLen = (int)MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                        var valOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 20, 2));
                        if (valLen >= 36 && valOff + 36 <= attrLen)
                        {
                            var stdAttrs = MemoryMarshal.Read<uint>(rec.Slice(attrOff + valOff + 32, 4));
                            if ((stdAttrs & FileAttrReparsePoint) != 0)
                                baseFlags |= FlagStdReparseAttr;
                            if ((stdAttrs & (FileAttrRecallOnDataAccess | FileAttrRecallOnOpen | FileAttrOffline)) != 0)
                                baseFlags |= FlagDehydratedCloud;
                        }
                        break;
                    }
                    case AttrReparsePoint:
                    {
                        if (!nonResident)
                        {
                            var valLen = (int)MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                            var valOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 20, 2));
                            if (valLen >= 4 && valOff + 4 <= attrLen)
                            {
                                var tag = MemoryMarshal.Read<uint>(rec.Slice(attrOff + valOff, 4));
                                parsedReparseTag = tag;
                                if ((tag & ReparseTagNameSurrogateBit) != 0)
                                    baseFlags |= FlagReparsePoint;
                                else if (tag == ReparseTagWof || DirectoryJunction.IsCloudReparseTag(tag))
                                    baseFlags |= FlagHasNonSurrogateReparse;
                                else
                                    baseFlags |= FlagHasNonSurrogateReparse;
                            }
                            else
                            {
                                baseFlags |= FlagReparsePoint;
                            }
                        }
                        else
                        {
                            baseFlags |= FlagReparsePoint;
                        }
                        break;
                    }
                    case AttrFileName when !nonResident:
                    {
                        var valLen = (int)MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                        var valOff = MemoryMarshal.Read<ushort>(rec.Slice(attrOff + 20, 2));
                        if (valLen >= 66 && valOff + valLen <= attrLen)
                        {
                            var fn = rec.Slice(attrOff + valOff, valLen);
                            var ns = fn[65];
                            if (ns == 2) // DOS 8.3 short name: ignore.
                                break;

                            var fnNameLen = fn[64];
                            if (66 + fnNameLen * 2 > valLen)
                                break;

                            var parentRef = MemoryMarshal.Read<ulong>(fn.Slice(0, 8));
                            var parentFrnLong = (long)(parentRef & 0x0000_FFFF_FFFF_FFFFUL);
                            if ((ulong)parentFrnLong >= (ulong)recordCount)
                                break;
                            var parentFrn = (int)parentFrnLong;

                            var fnFlags = MemoryMarshal.Read<uint>(fn.Slice(56, 4));
                            var entryIsDir = isDirectory || (fnFlags & FileNameFlagDirectory) != 0;
                            if (isExtension)
                            {
                                var name = entryIsDir ? Encoding.Unicode.GetString(fn.Slice(66, fnNameLen * 2)) : null;
                                local.ExtensionNames.Add((targetFrn, parentFrn, name, ns, entryIsDir));
                            }
                            else if (entryIsDir)
                            {
                                baseFirstParent = parentFrn;
                                baseHasParent = true;
                                if (ns is 1 or 3 || !baseHasWin32Name)
                                {
                                    baseDirName = Encoding.Unicode.GetString(fn.Slice(66, fnNameLen * 2));
                                    if (ns is 1 or 3)
                                        baseHasWin32Name = true;
                                }
                            }
                            else
                            {
                                if (!baseHasParent)
                                {
                                    baseFirstParent = parentFrn;
                                    baseHasParent = true;
                                }
                                else
                                {
                                    local.ExtraParents.Add((targetFrn, parentFrn));
                                }
                            }
                        }
                        break;
                    }
                    case AttrData when nameLen == 0:
                    {
                        if (!nonResident)
                        {
                            var valLen = MemoryMarshal.Read<uint>(rec.Slice(attrOff + 16, 4));
                            extSize = valLen;
                            extHasSize = true;
                        }
                        else if (attrLen >= 56)
                        {
                            var lowestVcn = MemoryMarshal.Read<long>(rec.Slice(attrOff + 16, 8));
                            if (lowestVcn == 0)
                            {
                                var dataSize = MemoryMarshal.Read<long>(rec.Slice(attrOff + 48, 8));
                                if (dataSize >= 0)
                                {
                                    extSize = dataSize;
                                    extHasSize = true;
                                }
                            }
                        }
                        break;
                    }
                }

                attrOff += (int)attrLen;
            }

            if (parsedReparseTag != 0)
                local.ReparseTags.Add((targetFrn, parsedReparseTag));

            if (isExtension)
            {
                if (baseFlags != 0 || extHasSize)
                    local.ExtensionUpdates.Add((targetFrn, baseFlags, extSize, extHasSize));
            }
            else
            {
                if (baseHasParent)
                {
                    _firstParent[targetFrn] = baseFirstParent;
                    baseFlags |= FlagHasParent;
                }
                if (baseHasWin32Name)
                    baseFlags |= FlagHasWin32DirName;
                if (extHasSize)
                    _fileSizes[targetFrn] = extSize;
                _flags[targetFrn] = baseFlags;
                if (baseDirName is not null)
                    local.DirNames.Add((targetFrn, baseDirName));
            }
        }

        public void MergeWorkers(WorkerLocalState[] workers)
        {
            foreach (var w in workers)
                MergeWorker(w);
        }

        private void MergeWorker(WorkerLocalState w)
        {
            foreach (var (frn, name) in w.DirNames)
                _dirNames[frn] = name;

            foreach (var (frn, tag) in w.ReparseTags)
                _reparseTags[frn] = tag;

            foreach (var (frn, parentFrn) in w.ExtraParents)
                AddFileParent(frn, parentFrn);

            foreach (var (baseFrn, flagsOr, size, hasSize) in w.ExtensionUpdates)
            {
                _flags[baseFrn] |= flagsOr;
                if (hasSize)
                    _fileSizes[baseFrn] = size;
            }

            foreach (var (baseFrn, parentFrn, dirName, ns, isDir) in w.ExtensionNames)
            {
                if (isDir || (_flags[baseFrn] & FlagDirectory) != 0)
                {
                    _firstParent[baseFrn] = parentFrn;
                    _flags[baseFrn] |= FlagHasParent;
                    if (dirName is not null && (ns is 1 or 3 || (_flags[baseFrn] & FlagHasWin32DirName) == 0))
                    {
                        _dirNames[baseFrn] = dirName;
                        if (ns is 1 or 3)
                            _flags[baseFrn] |= FlagHasWin32DirName;
                    }
                }
                else
                {
                    AddFileParent(baseFrn, parentFrn);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void AddFileParent(int fileFrn, int parentFrn)
        {
            if ((_flags[fileFrn] & FlagHasParent) == 0)
            {
                _firstParent[fileFrn] = parentFrn;
                _flags[fileFrn] |= FlagHasParent;
                return;
            }

            if ((_flags[fileFrn] & FlagHasMultipleParents) == 0)
            {
                _flags[fileFrn] |= FlagHasMultipleParents;
                _hardlinkParents[fileFrn] = [_firstParent[fileFrn], parentFrn];
            }
            else
            {
                _hardlinkParents[fileFrn].Add(parentFrn);
            }
        }

        public NtfsVolumeSnapshot Build(string volumeRoot, long scanMilliseconds)
        {
            // Merge any records parsed via the single-threaded ParseRecord(rec, frn) overload.
            MergeWorker(_singleThreadLocal);

            var isReparse = new bool[recordCount];
            var firstChild = new int[recordCount];
            var nextSibling = new int[recordCount];
            Array.Fill(firstChild, -1);
            Array.Fill(nextSibling, -1);

            var directFileBytes = new long[recordCount];
            var directHardlinkBytes = new long[recordCount];
            var directFileCount = new int[recordCount];
            var hardlinks = new List<NtfsHardlink>(_hardlinkParents.Count);
            var dirCount = 0;
            var fileCount = 0;

            for (var frn = 0; frn < recordCount; frn++)
            {
                var f = _flags[frn];
                if ((f & FlagInUse) == 0)
                    continue;

                var isDir = (f & FlagDirectory) != 0;
                // Only NameSurrogate reparse points (junctions, symlinks) or unknown/unparsed reparse points
                // block descent. Non-surrogate reparse points such as WOF and Cloud placeholders are traversed normally.
                var reparse = (f & FlagReparsePoint) != 0
                    || ((f & FlagStdReparseAttr) != 0 && (f & FlagHasNonSurrogateReparse) == 0);
                isReparse[frn] = reparse;

                if (isDir)
                {
                    dirCount++;
                    if (frn != RootDirectoryFrn && (f & FlagHasParent) != 0)
                    {
                        var p = _firstParent[frn];
                        if ((uint)p < (uint)recordCount && p != frn && (_flags[p] & (FlagInUse | FlagDirectory)) == (FlagInUse | FlagDirectory))
                        {
                            nextSibling[frn] = firstChild[p];
                            firstChild[p] = frn;
                        }
                    }
                }
                else
                {
                    fileCount++;
                    if (reparse || (f & FlagHasParent) == 0)
                        continue;

                    // Dehydrated cloud-only placeholder files occupy 0 local bytes on disk.
                    var isDehydratedCloud = (f & FlagDehydratedCloud) != 0
                        && _reparseTags.TryGetValue(frn, out var fileTag)
                        && DirectoryJunction.IsCloudReparseTag(fileTag);
                    var size = isDehydratedCloud ? 0L : _fileSizes[frn];

                    if ((f & FlagHasMultipleParents) != 0 && _hardlinkParents.TryGetValue(frn, out var parents))
                    {
                        var parentArr = parents.ToArray();
                        if (size > 0)
                            hardlinks.Add(new NtfsHardlink(size, parentArr));
                        foreach (var p in parentArr)
                        {
                            if ((uint)p < (uint)recordCount)
                            {
                                directFileCount[p]++;
                                if (size > 0)
                                    directHardlinkBytes[p] += size;
                            }
                        }
                    }
                    else
                    {
                        var p = _firstParent[frn];
                        if ((uint)p < (uint)recordCount)
                        {
                            directFileCount[p]++;
                            if (size > 0)
                                directFileBytes[p] += size;
                        }
                    }
                }
            }

            var tin = new int[recordCount];
            var tout = new int[recordCount];
            var subtreeBytes = new long[recordCount];
            var subtreeAllBytes = new long[recordCount];
            var subtreeFileCount = new int[recordCount];
            var subtreeDirCount = new int[recordCount];
            var timer = 0;

            if (RootDirectoryFrn < recordCount && (_flags[RootDirectoryFrn] & (FlagInUse | FlagDirectory)) == (FlagInUse | FlagDirectory))
            {
                var stackNode = new int[Math.Min(recordCount, 65536)];
                var stackNextChild = new int[stackNode.Length];
                var top = 0;

                void Push(int node)
                {
                    if (top == stackNode.Length)
                    {
                        Array.Resize(ref stackNode, stackNode.Length * 2);
                        Array.Resize(ref stackNextChild, stackNextChild.Length * 2);
                    }
                    tin[node] = ++timer;
                    subtreeBytes[node] = directFileBytes[node];
                    subtreeAllBytes[node] = directFileBytes[node] + directHardlinkBytes[node];
                    subtreeFileCount[node] = directFileCount[node];
                    subtreeDirCount[node] = 0;
                    stackNode[top] = node;
                    stackNextChild[top] = isReparse[node] ? -1 : firstChild[node];
                    top++;
                }

                Push(RootDirectoryFrn);
                while (top > 0)
                {
                    var idx = top - 1;
                    var u = stackNode[idx];
                    var child = stackNextChild[idx];
                    if (child != -1)
                    {
                        stackNextChild[idx] = nextSibling[child];
                        if (isReparse[child])
                        {
                            // Count the visible reparse directory entry itself without descending into its target.
                            subtreeDirCount[u]++;
                        }
                        else if (tin[child] == 0)
                        {
                            Push(child);
                        }
                    }
                    else
                    {
                        tout[u] = timer;
                        top--;
                        if (top > 0)
                        {
                            var parent = stackNode[top - 1];
                            subtreeBytes[parent] += subtreeBytes[u];
                            subtreeAllBytes[parent] += subtreeAllBytes[u];
                            subtreeFileCount[parent] += subtreeFileCount[u];
                            subtreeDirCount[parent] += subtreeDirCount[u] + 1;
                        }
                    }
                }
            }

            return new NtfsVolumeSnapshot(
                volumeRoot,
                recordCount,
                dirCount,
                fileCount,
                hardlinks.ToArray(),
                scanMilliseconds,
                firstChild,
                nextSibling,
                _firstParent,
                isReparse,
                tin,
                tout,
                directFileBytes,
                directHardlinkBytes,
                directFileCount,
                subtreeBytes,
                subtreeAllBytes,
                subtreeFileCount,
                subtreeDirCount,
                _dirNames,
                _reparseTags
            );
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NtfsVolumeDataBuffer
    {
        public long VolumeSerialNumber;
        public long NumberSectors;
        public long TotalClusters;
        public long FreeClusters;
        public long TotalReserved;
        public uint BytesPerSector;
        public uint BytesPerCluster;
        public uint BytesPerFileRecordSegment;
        public uint ClustersPerFileRecordSegment;
        public long MftValidDataLength;
        public long MftStartLcn;
        public long Mft2StartLcn;
        public long MftZoneStart;
        public long MftZoneEnd;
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
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadFile(
        SafeFileHandle hFile,
        void* lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped
    );
}

internal readonly record struct NtfsHardlink(long Size, int[] Parents);

/// <summary>Scoped per-volume MFT cache alive during a single Disk Space scan pass.</summary>
public sealed class NtfsScanScope : IDisposable
{
    private readonly NtfsScanScope? _previous;
    private readonly ConcurrentDictionary<string, Lazy<NtfsVolumeSnapshot?>> _volumes =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal NtfsScanScope(NtfsScanScope? previous) => _previous = previous;

    public NtfsVolumeSnapshot? PreloadVolume(string volumeRoot, CancellationToken cancellationToken = default) =>
        GetOrScanVolume(volumeRoot, cancellationToken);

    internal NtfsVolumeSnapshot? GetOrScanVolume(string volumeRoot, CancellationToken cancellationToken = default)
    {
        var normalized = NtfsMftScanner.NormalizeVolumeRoot(volumeRoot);
        if (normalized is null)
            return null;

        var lazy = _volumes.GetOrAdd(
            normalized,
            key => new Lazy<NtfsVolumeSnapshot?>(
                () => NtfsMftScanner.TryScanVolume(key, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication
            )
        );
        try
        {
            return lazy.Value;
        }
        catch (OperationCanceledException)
        {
            _volumes.TryRemove(new KeyValuePair<string, Lazy<NtfsVolumeSnapshot?>>(normalized, lazy));
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _volumes.Clear();
        NtfsMftScanner.RestoreScope(_previous);
    }
}

/// <summary>Read-only directory entry projection from an <see cref="NtfsVolumeSnapshot" />.</summary>
public readonly record struct NtfsDirectoryEntry(
    int Frn,
    string Name,
    long SubtreeBytes,
    long DirectFileBytes,
    int DirectFileCount,
    int SubtreeFileCount,
    int SubtreeDirCount,
    bool IsNameSurrogateReparse,
    uint ReparseTag
);

/// <summary>Immutable in-memory NTFS directory-size index built from a single <c>$MFT</c> pass.</summary>
public sealed class NtfsVolumeSnapshot
{
    private const int RootDirectoryFrn = 5;

    private readonly int[] _firstChild;
    private readonly int[] _nextSibling;
    private readonly int[] _parentFrn;
    private readonly bool[] _isReparse;
    private readonly int[] _tin;
    private readonly int[] _tout;
    private readonly long[] _directFileBytes;
    private readonly long[] _directHardlinkBytes;
    private readonly int[] _directFileCount;
    private readonly long[] _subtreeBytes;
    private readonly long[] _subtreeAllBytes;
    private readonly int[] _subtreeFileCount;
    private readonly int[] _subtreeDirCount;
    private readonly Dictionary<int, string> _dirNames;
    private readonly Dictionary<int, uint> _reparseTags;
    private readonly NtfsHardlink[] _hardlinks;

    public string VolumeRoot { get; }
    public int RecordCount { get; }
    public int DirectoryCount { get; }
    public int FileCount { get; }
    public int HardlinkCount => _hardlinks.Length;
    public long ScanMilliseconds { get; }

    internal NtfsVolumeSnapshot(
        string volumeRoot,
        int recordCount,
        int directoryCount,
        int fileCount,
        NtfsHardlink[] hardlinks,
        long scanMilliseconds,
        int[] firstChild,
        int[] nextSibling,
        int[] parentFrn,
        bool[] isReparse,
        int[] tin,
        int[] tout,
        long[] directFileBytes,
        long[] directHardlinkBytes,
        int[] directFileCount,
        long[] subtreeBytes,
        long[] subtreeAllBytes,
        int[] subtreeFileCount,
        int[] subtreeDirCount,
        Dictionary<int, string> dirNames,
        Dictionary<int, uint> reparseTags
    )
    {
        VolumeRoot = volumeRoot;
        RecordCount = recordCount;
        DirectoryCount = directoryCount;
        FileCount = fileCount;
        _hardlinks = hardlinks;
        ScanMilliseconds = scanMilliseconds;
        _firstChild = firstChild;
        _nextSibling = nextSibling;
        _parentFrn = parentFrn;
        _isReparse = isReparse;
        _tin = tin;
        _tout = tout;
        _directFileBytes = directFileBytes;
        _directHardlinkBytes = directHardlinkBytes;
        _directFileCount = directFileCount;
        _subtreeBytes = subtreeBytes;
        _subtreeAllBytes = subtreeAllBytes;
        _subtreeFileCount = subtreeFileCount;
        _subtreeDirCount = subtreeDirCount;
        _dirNames = dirNames;
        _reparseTags = reparseTags;
    }

    public NtfsDirectoryEntry GetRootEntry() => BuildEntry(RootDirectoryFrn, VolumeRoot);

    public bool TryGetDirectoryInfo(string directoryPath, out NtfsDirectoryEntry entry)
    {
        entry = default;
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        var full = Path.GetFullPath(directoryPath);
        if (full.Length > 3)
            full = Path.TrimEndingDirectorySeparator(full);
        var root = NtfsMftScanner.NormalizeVolumeRoot(full);
        if (!string.Equals(root, VolumeRoot, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryResolveDirectoryFrn(full, out var frn, allowTerminalReparse: true))
            return false;

        var name = frn == RootDirectoryFrn ? VolumeRoot : (_dirNames.TryGetValue(frn, out var n) ? n : Path.GetFileName(full));
        entry = BuildEntry(frn, name);
        return true;
    }

    public bool TryGetChildDirectories(string directoryPath, out List<NtfsDirectoryEntry> children)
    {
        children = [];
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;

        var full = Path.GetFullPath(directoryPath);
        if (full.Length > 3)
            full = Path.TrimEndingDirectorySeparator(full);
        var root = NtfsMftScanner.NormalizeVolumeRoot(full);
        if (!string.Equals(root, VolumeRoot, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryResolveDirectoryFrn(full, out var frn, allowTerminalReparse: true))
            return false;

        if (_isReparse[frn])
            return true; // Never traverse children of a NameSurrogate reparse point.

        GetChildDirectoriesByFrn(frn, children);
        return true;
    }

    public void GetChildDirectoriesByFrn(int parentFrn, List<NtfsDirectoryEntry> destination)
    {
        if ((uint)parentFrn >= (uint)_firstChild.Length || _isReparse[parentFrn])
            return;

        for (var child = _firstChild[parentFrn]; child != -1; child = _nextSibling[child])
        {
            if (!_dirNames.TryGetValue(child, out var name) || string.IsNullOrEmpty(name))
                continue;
            // Skip NTFS root metadata pseudo-dir "." if ever linked.
            if (name == ".")
                continue;
            destination.Add(BuildEntry(child, name));
        }
    }

    /// <summary>
    ///     Returns all reachable directory junctions (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) indexed in this snapshot
    ///     without traversing into any NameSurrogate reparse point.
    /// </summary>
    public List<(string FullPath, uint ReparseTag)> GetMountPointDirectories()
    {
        var results = new List<(string FullPath, uint ReparseTag)>();
        var segments = new List<string>(16);

        foreach (var (frn, tag) in _reparseTags)
        {
            if (tag != DirectoryJunction.IoReparseTagMountPoint)
                continue;
            if ((uint)frn >= (uint)_parentFrn.Length || !_dirNames.ContainsKey(frn))
                continue;

            segments.Clear();
            var cur = frn;
            var reachedRoot = false;
            var guard = 0;
            while (guard++ < 128)
            {
                if (cur == RootDirectoryFrn)
                {
                    reachedRoot = true;
                    break;
                }
                if ((uint)cur >= (uint)_parentFrn.Length || !_dirNames.TryGetValue(cur, out var seg))
                    break;
                if (cur != frn && _isReparse[cur])
                    break; // Ignore junctions sitting inside another reparse directory.
                segments.Add(seg);
                var p = _parentFrn[cur];
                if (p == cur)
                    break;
                cur = p;
            }

            if (!reachedRoot || segments.Count == 0)
                continue;

            segments.Reverse();
            var fullPath = VolumeRoot + string.Join('\\', segments);
            results.Add((fullPath, tag));
        }

        return results;
    }

    /// <summary>
    ///     Searches indexed directory names (or full paths for multi-segment queries) matching all
    ///     <paramref name="terms" /> and returns the largest matches up to <paramref name="maxResults" />.
    /// </summary>
    public List<string> SearchDirectoryPaths(string[] terms, int maxResults = 150)
    {
        if (terms.Length == 0 || maxResults <= 0)
            return [];

        var candidates = new List<(int Frn, long Bytes)>();
        foreach (var (frn, name) in _dirNames)
        {
            if (frn == RootDirectoryFrn || (uint)frn >= (uint)_parentFrn.Length)
                continue;
            if (_tin[frn] == 0 && !_isReparse[frn])
                continue;

            // Fast path: check leaf name first for single-term or all-in-name queries.
            var allInName = true;
            for (var i = 0; i < terms.Length; i++)
            {
                if (!name.Contains(terms[i], StringComparison.OrdinalIgnoreCase))
                {
                    allInName = false;
                    break;
                }
            }

            if (allInName)
            {
                var bytes = _isReparse[frn] ? 0L : _subtreeAllBytes[frn];
                candidates.Add((frn, bytes));
            }
        }

        if (candidates.Count == 0 && terms.Length > 1)
        {
            // Multi-term path fallback: require at least the last term in the leaf name before reconstructing.
            var lastTerm = terms[^1];
            var segs = new List<string>(16);
            foreach (var (frn, name) in _dirNames)
            {
                if (frn == RootDirectoryFrn || (uint)frn >= (uint)_parentFrn.Length)
                    continue;
                if (!name.Contains(lastTerm, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TryBuildFullPath(frn, segs, out var fullPath))
                {
                    var allMatch = true;
                    for (var i = 0; i < terms.Length; i++)
                    {
                        if (!fullPath.Contains(terms[i], StringComparison.OrdinalIgnoreCase))
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    if (allMatch)
                    {
                        var bytes = _isReparse[frn] ? 0L : _subtreeAllBytes[frn];
                        candidates.Add((frn, bytes));
                    }
                }
            }
        }

        if (candidates.Count == 0)
            return [];

        candidates.Sort(static (a, b) => b.Bytes.CompareTo(a.Bytes));
        var results = new List<string>(Math.Min(maxResults, candidates.Count));
        var segments = new List<string>(16);
        foreach (var (frn, _) in candidates)
        {
            if (results.Count >= maxResults)
                break;
            if (TryBuildFullPath(frn, segments, out var fullPath))
                results.Add(fullPath);
        }
        return results;
    }

    private bool TryBuildFullPath(int frn, List<string> segments, out string fullPath)
    {
        segments.Clear();
        var cur = frn;
        var guard = 0;
        while (guard++ < 128)
        {
            if (cur == RootDirectoryFrn)
            {
                if (segments.Count == 0)
                {
                    fullPath = VolumeRoot;
                    return true;
                }
                segments.Reverse();
                fullPath = VolumeRoot + string.Join('\\', segments);
                return true;
            }
            if ((uint)cur >= (uint)_parentFrn.Length || !_dirNames.TryGetValue(cur, out var seg))
                break;
            if (cur != frn && _isReparse[cur])
                break;
            segments.Add(seg);
            var p = _parentFrn[cur];
            if (p == cur)
                break;
            cur = p;
        }
        fullPath = "";
        return false;
    }

    private NtfsDirectoryEntry BuildEntry(int frn, string name)
    {
        var isSurrogate = _isReparse[frn];
        _reparseTags.TryGetValue(frn, out var tag);
        if (isSurrogate)
        {
            return new NtfsDirectoryEntry(
                frn,
                name,
                SubtreeBytes: 0,
                DirectFileBytes: 0,
                DirectFileCount: 0,
                SubtreeFileCount: 0,
                SubtreeDirCount: 0,
                IsNameSurrogateReparse: true,
                ReparseTag: tag
            );
        }

        return new NtfsDirectoryEntry(
            frn,
            name,
            SubtreeBytes: _subtreeAllBytes[frn],
            DirectFileBytes: _directFileBytes[frn] + _directHardlinkBytes[frn],
            DirectFileCount: _directFileCount[frn],
            SubtreeFileCount: _subtreeFileCount[frn],
            SubtreeDirCount: _subtreeDirCount[frn],
            IsNameSurrogateReparse: false,
            ReparseTag: tag
        );
    }

    public bool TryGetDirectorySize(
        string directoryPath,
        out long sizeBytes,
        bool excludeExternalHardlinks = false
    ) => TryGetDirectoriesSize([directoryPath], out sizeBytes, excludeExternalHardlinks);

    public bool TryGetDirectoriesSize(
        IReadOnlyList<string> directoryPaths,
        out long sizeBytes,
        bool excludeExternalHardlinks = false
    )
    {
        sizeBytes = 0;
        if (directoryPaths.Count == 0)
            return true;

        var resolvedFrns = new List<int>(directoryPaths.Count);
        foreach (var rawPath in directoryPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            var root = NtfsMftScanner.NormalizeVolumeRoot(full);
            if (!string.Equals(root, VolumeRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!TryResolveDirectoryFrn(full, out var frn))
            {
                if (Directory.Exists(full))
                    return false;
                continue;
            }

            if (!resolvedFrns.Contains(frn))
                resolvedFrns.Add(frn);
        }

        if (resolvedFrns.Count == 0)
            return true;

        var roots = new List<int>(resolvedFrns.Count);
        foreach (var frn in resolvedFrns)
        {
            var nested = false;
            foreach (var other in resolvedFrns)
            {
                if (other != frn && IsDescendant(frn, other))
                {
                    nested = true;
                    break;
                }
            }
            if (!nested)
                roots.Add(frn);
        }

        long total = 0;
        if (!excludeExternalHardlinks)
        {
            foreach (var rootFrn in roots)
                total += _subtreeAllBytes[rootFrn];
            sizeBytes = total;
            return true;
        }

        foreach (var rootFrn in roots)
            total += _subtreeBytes[rootFrn];

        if (_hardlinks.Length > 0)
        {
            foreach (var hl in _hardlinks)
            {
                var insideCount = 0;
                foreach (var parent in hl.Parents)
                {
                    if ((uint)parent >= (uint)_tin.Length || _tin[parent] == 0)
                        continue;

                    foreach (var rootFrn in roots)
                    {
                        if (IsDescendant(parent, rootFrn))
                        {
                            insideCount++;
                            break;
                        }
                    }
                }

                if (insideCount == hl.Parents.Length)
                    total += hl.Size;
            }
        }

        sizeBytes = total;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsDescendant(int node, int ancestor)
    {
        var t = _tin[node];
        return t != 0 && t >= _tin[ancestor] && _tout[node] <= _tout[ancestor];
    }

    private bool TryResolveDirectoryFrn(string fullPath, out int frn, bool allowTerminalReparse = false)
    {
        frn = RootDirectoryFrn;
        if (RootDirectoryFrn >= _tin.Length || _tin[RootDirectoryFrn] == 0 || _isReparse[RootDirectoryFrn])
            return false;

        var relative = fullPath.Length <= 3 ? "" : fullPath[3..];
        if (relative.Length == 0)
            return true;

        var cur = RootDirectoryFrn;
        var start = 0;
        while (start < relative.Length)
        {
            var sep = relative.IndexOfAny(['\\', '/'], start);
            var segment = sep < 0 ? relative.AsSpan(start) : relative.AsSpan(start, sep - start);
            start = sep < 0 ? relative.Length : sep + 1;
            if (segment.Length == 0)
                continue;

            var isLast = start >= relative.Length;
            var matched = -1;
            for (var child = _firstChild[cur]; child != -1; child = _nextSibling[child])
            {
                if (_dirNames.TryGetValue(child, out var childName)
                    && segment.Equals(childName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    matched = child;
                    break;
                }
            }

            if (matched < 0)
                return false;

            if (_isReparse[matched])
            {
                if (isLast && allowTerminalReparse)
                {
                    frn = matched;
                    return true;
                }
                return false;
            }

            if (_tin[matched] == 0)
                return false;

            cur = matched;
        }

        frn = cur;
        return true;
    }
}
