using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace JeekWindowsOptimizer;

public enum DiskTreeScanEngine
{
    None,
    NtfsMft,
    Win32Fallback,
}

public enum DiskTreeMutationKind
{
    Deleted,
    Relocated,
    Restored,
    Retargeted,
}

internal interface IRelocationRecordStore
{
    IReadOnlyList<RelocatedDirectoryRecord> GetAll();
    bool ContainsSource(string sourcePath);
    void Upsert(string sourcePath, string targetPath, long lastKnownBytes);
    void Remove(string sourcePath);
}

internal sealed class AppSettingsRelocationRecordStore : IRelocationRecordStore
{
    public static AppSettingsRelocationRecordStore Instance { get; } = new();

    public IReadOnlyList<RelocatedDirectoryRecord> GetAll() => AppSettingsStore.GetRelocatedDirectories();
    public bool ContainsSource(string sourcePath) => AppSettingsStore.IsManagedRelocatedSource(sourcePath);
    public void Upsert(string sourcePath, string targetPath, long lastKnownBytes) =>
        AppSettingsStore.UpsertRelocatedDirectory(sourcePath, targetPath, lastKnownBytes);
    public void Remove(string sourcePath) => AppSettingsStore.RemoveRelocatedDirectory(sourcePath);
}

internal readonly record struct DiskTreeScanProgress(
    int ScannedDirectories,
    int ScannedFiles,
    long TotalBytes,
    int? Percent = null
);

internal sealed record DiskTreeScanResult(
    string RootPath,
    DiskTreeScanEngine Engine,
    long ElapsedMilliseconds,
    long IndexedBytes,
    long VolumeTotalBytes,
    long VolumeFreeBytes,
    int TotalFiles,
    int TotalDirectories,
    int RelocatedCount
);

internal sealed record RelocatedDirectorySummary(
    string SourcePath,
    string TargetPath,
    bool IsManaged,
    bool LinkExists,
    bool TargetExists,
    long LastKnownBytes,
    DateTimeOffset? RelocatedAtUtc
);

/// <summary>
///     Mutable directory/file node in the C: drive space tree.
///     Supports lazy child materialization from an MFT snapshot, lazy direct-file enumeration,
///     lazy reparse target resolution, and <c>O(Depth)</c> incremental updates after mutations.
/// </summary>
internal sealed class DiskTreeNode
{
    public string Name { get; }
    public string FullPath { get; }
    public bool IsDirectory { get; }
    public DiskTreeNode? Parent { get; internal set; }

    public int Frn { get; internal set; } = -1;
    public long SizeBytes { get; internal set; }
    public long DirectFileBytes { get; internal set; }
    public int DirectFileCount { get; internal set; }
    public int SubtreeFileCount { get; internal set; }
    public int SubtreeDirCount { get; internal set; }

    public bool IsReparsePoint { get; internal set; }
    public uint ReparseTag { get; internal set; }
    public bool IsCloudPlaceholder { get; internal set; }
    public bool IsAccessDenied { get; internal set; }

    public bool ReparseTargetResolved { get; internal set; }
    public string? ReparseTarget { get; internal set; }
    public bool IsRelocatedJunction { get; internal set; }
    public bool IsManagedRelocation { get; internal set; }

    internal bool ChildrenLoaded { get; set; }
    public List<DiskTreeNode> Children { get; } = [];

    internal bool DirectFilesLoaded { get; set; }
    public List<DiskTreeNode> DirectFiles { get; } = [];

    public bool IsJunction => IsDirectory && IsReparsePoint && ReparseTag == DirectoryJunction.IoReparseTagMountPoint;
    public bool IsSymbolicLink => IsReparsePoint && ReparseTag == DirectoryJunction.IoReparseTagSymlink;

    public double ShareOfParent =>
        Parent is { SizeBytes: > 0 } ? Math.Clamp((double)SizeBytes / Parent.SizeBytes, 0d, 1d) : 0d;

    public DiskTreeNode(string name, string fullPath, bool isDirectory, DiskTreeNode? parent)
    {
        Name = name;
        FullPath = fullPath;
        IsDirectory = isDirectory;
        Parent = parent;
    }

    public void EnsureReparseTargetResolved(IRelocationRecordStore recordStore)
    {
        if (ReparseTargetResolved)
            return;

        if (!IsReparsePoint)
        {
            ReparseTargetResolved = true;
            return;
        }

        if (DirectoryJunction.TryGetReparsePointInfo(FullPath, out var info))
        {
            ReparseTag = info.Tag;
            IsCloudPlaceholder = info.IsCloudPlaceholder;
            ReparseTarget = info.EffectiveTarget;
            if (info.IsMountPoint && !info.IsVolumeMountPoint && !string.IsNullOrWhiteSpace(ReparseTarget))
            {
                var sourceRoot = Path.GetPathRoot(FullPath);
                var targetRoot = Path.GetPathRoot(ReparseTarget);
                var crossDrive = !string.IsNullOrEmpty(sourceRoot)
                    && !string.IsNullOrEmpty(targetRoot)
                    && !string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase);
                IsManagedRelocation = recordStore.ContainsSource(FullPath);
                IsRelocatedJunction = IsManagedRelocation || crossDrive;
            }
        }

        ReparseTargetResolved = true;
    }

    internal void SortChildrenBySize() =>
        Children.Sort(static (a, b) =>
        {
            var cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

    internal void SortDirectFilesBySize() =>
        DirectFiles.Sort(static (a, b) =>
        {
            var cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });
}

/// <summary>
///     Manages the C: drive (or test root) space tree:
///     prefers NTFS <c>$MFT</c> direct scan and falls back to parallel Win32 enumeration when
///     <c>$MFT</c> access is unavailable or a non-root subtree is scanned.
/// </summary>
internal sealed partial class DiskTreeIndexService
{
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeOffline = 0x00001000;
    private const uint FileAttributeRecallOnOpen = 0x00040000;
    private const uint FileAttributeRecallOnDataAccess = 0x00400000;

    private const uint ReparseTagNameSurrogateBit = 0x20000000;
    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const uint FindFirstExLargeFetch = 0x00000002;
    private const int ErrorAccessDenied = 5;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private readonly Lock _treeLock = new();
    private readonly IRelocationRecordStore _recordStore;
    private NtfsVolumeSnapshot? _mftSnapshot;
    private readonly Dictionary<string, DiskTreeNode> _nodeIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _discoveredJunctionPaths = new(StringComparer.OrdinalIgnoreCase);
    private List<RelocatedDirectorySummary>? _syntheticRelocatedOverride;

    public DiskTreeNode? Root { get; private set; }
    public string RootPath { get; private set; } = "";
    public DiskTreeScanEngine Engine { get; private set; } = DiskTreeScanEngine.None;
    public long LastScanMilliseconds { get; private set; }
    public long VolumeTotalBytes { get; private set; }
    public long VolumeFreeBytes { get; private set; }
    public long VolumeUsedBytes => Math.Max(0, VolumeTotalBytes - VolumeFreeBytes);
    public bool HasIndex => Root is not null;
    internal NtfsVolumeSnapshot? CurrentMftSnapshot { get { lock (_treeLock) return _mftSnapshot; } }

    public DiskTreeIndexService(IRelocationRecordStore? recordStore = null)
    {
        _recordStore = recordStore ?? AppSettingsRelocationRecordStore.Instance;
    }

    public void Clear()
    {
        lock (_treeLock)
        {
            _syntheticRelocatedOverride = null;
            _mftSnapshot = null;
            Root = null;
            RootPath = "";
            Engine = DiskTreeScanEngine.None;
            LastScanMilliseconds = 0;
            VolumeTotalBytes = 0;
            VolumeFreeBytes = 0;
            _nodeIndex.Clear();
            _discoveredJunctionPaths.Clear();
        }
    }

    public Task<DiskTreeScanResult> ScanAsync(
        string? rootPath = null,
        bool forceWin32Fallback = false,
        IProgress<DiskTreeScanProgress>? progress = null,
        CancellationToken cancellationToken = default
    ) => Task.Run(() => Scan(rootPath, forceWin32Fallback, progress, cancellationToken), cancellationToken);

    public DiskTreeScanResult Scan(
        string? rootPath = null,
        bool forceWin32Fallback = false,
        IProgress<DiskTreeScanProgress>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        var targetRoot = string.IsNullOrWhiteSpace(rootPath)
            ? DiskSpaceItemManager.SystemDriveRoot
            : DirectoryJunction.NormalizeDisplayPath(rootPath);
        var driveRoot = Path.GetPathRoot(targetRoot) ?? targetRoot;
        var isVolumeRoot = string.Equals(targetRoot.TrimEnd('\\'), driveRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        if (isVolumeRoot)
            targetRoot = driveRoot;

        var sw = Stopwatch.StartNew();
        long volTotal = 0, volFree = 0;
        try
        {
            var di = new DriveInfo(driveRoot);
            if (di.IsReady)
            {
                volTotal = di.TotalSize;
                volFree = di.AvailableFreeSpace;
            }
        }
        catch
        {
            // Drive info unavailable.
        }

        NtfsVolumeSnapshot? snapshot = null;
        if (!forceWin32Fallback && isVolumeRoot)
        {
            Action<int, int>? chunkProgress = progress is null
                ? null
                : (done, total) =>
                {
                    if (total > 0)
                        progress.Report(new DiskTreeScanProgress(0, 0, 0, Math.Clamp(done * 95 / total, 1, 95)));
                };
            snapshot = NtfsMftScanner.TryScanVolume(driveRoot, cancellationToken, chunkProgress);
        }

        DiskTreeNode newRoot;
        DiskTreeScanEngine usedEngine;
        var newIndex = new Dictionary<string, DiskTreeNode>(StringComparer.OrdinalIgnoreCase);
        var newJunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (snapshot is not null)
        {
            usedEngine = DiskTreeScanEngine.NtfsMft;
            var rootEntry = snapshot.GetRootEntry();
            newRoot = CreateNodeFromMftEntry(rootEntry, targetRoot, parent: null);
            newIndex[targetRoot] = newRoot;

            foreach (var (juncPath, _) in snapshot.GetMountPointDirectories())
                newJunctions.Add(juncPath);

            // Eagerly materialize top-level children so root summaries are immediately ready.
            LoadChildrenFromMft(newRoot, snapshot, newIndex);
            progress?.Report(new DiskTreeScanProgress(newRoot.SubtreeDirCount + 1, newRoot.SubtreeFileCount, newRoot.SizeBytes));
        }
        else
        {
            usedEngine = DiskTreeScanEngine.Win32Fallback;
            newRoot = ScanWin32Parallel(targetRoot, newIndex, newJunctions, progress, cancellationToken);
        }

        sw.Stop();

        lock (_treeLock)
        {
            _syntheticRelocatedOverride = null;
            _mftSnapshot = snapshot;
            Root = newRoot;
            RootPath = targetRoot;
            Engine = usedEngine;
            LastScanMilliseconds = sw.ElapsedMilliseconds;
            VolumeTotalBytes = volTotal;
            VolumeFreeBytes = volFree;

            _nodeIndex.Clear();
            foreach (var kv in newIndex)
                _nodeIndex[kv.Key] = kv.Value;

            _discoveredJunctionPaths.Clear();
            foreach (var jp in newJunctions)
                _discoveredJunctionPaths.Add(jp);
        }

        var relocatedCount = GetRelocatedDirectories().Count;
        return new DiskTreeScanResult(
            targetRoot,
            usedEngine,
            sw.ElapsedMilliseconds,
            newRoot.SizeBytes,
            volTotal,
            volFree,
            newRoot.SubtreeFileCount,
            newRoot.SubtreeDirCount,
            relocatedCount
        );
    }

    /// <summary>
    ///     Reuses an already-scanned <see cref="NtfsVolumeSnapshot" /> (for example captured during the
    ///     Disk Space cleanup scan) so switching to Space Analysis opens instantaneously without a second MFT pass.
    /// </summary>
    public DiskTreeScanResult LoadFromMftSnapshot(NtfsVolumeSnapshot snapshot, bool computeRelocatedCount = true)
    {
        var targetRoot = snapshot.VolumeRoot;
        long volTotal = 0, volFree = 0;
        if (TryReadVolumeSpace(targetRoot) is { } space)
        {
            volTotal = space.TotalBytes;
            volFree = space.FreeBytes;
        }

        var newIndex = new Dictionary<string, DiskTreeNode>(StringComparer.OrdinalIgnoreCase);
        var newJunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootEntry = snapshot.GetRootEntry();
        var newRoot = CreateNodeFromMftEntry(rootEntry, targetRoot, parent: null);
        newIndex[targetRoot] = newRoot;

        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("Mft.GetMountPointDirectories"))
            foreach (var (juncPath, _) in snapshot.GetMountPointDirectories())
                newJunctions.Add(juncPath);

        using (Mcp.DiskSpaceTreeSwitchProbe.Measure("Mft.LoadChildrenFromMft"))
            LoadChildrenFromMft(newRoot, snapshot, newIndex);

        lock (_treeLock)
        {
            _syntheticRelocatedOverride = null;
            _mftSnapshot = snapshot;
            Root = newRoot;
            RootPath = targetRoot;
            Engine = DiskTreeScanEngine.NtfsMft;
            LastScanMilliseconds = snapshot.ScanMilliseconds;
            VolumeTotalBytes = volTotal;
            VolumeFreeBytes = volFree;

            _nodeIndex.Clear();
            foreach (var kv in newIndex)
                _nodeIndex[kv.Key] = kv.Value;

            _discoveredJunctionPaths.Clear();
            foreach (var jp in newJunctions)
                _discoveredJunctionPaths.Add(jp);
        }

        var relocatedCount = 0;
        if (computeRelocatedCount)
        {
            using (Mcp.DiskSpaceTreeSwitchProbe.Measure("Mft.GetRelocatedDirectories", $"junctions={newJunctions.Count}"))
                relocatedCount = GetRelocatedDirectories().Count;
        }
        return new DiskTreeScanResult(
            targetRoot,
            DiskTreeScanEngine.NtfsMft,
            snapshot.ScanMilliseconds,
            newRoot.SizeBytes,
            volTotal,
            volFree,
            newRoot.SubtreeFileCount,
            newRoot.SubtreeDirCount,
            relocatedCount
        );
    }

    internal void LoadSyntheticForProbe(
        DiskTreeNode root,
        long volumeTotalBytes,
        long volumeFreeBytes,
        IReadOnlyList<RelocatedDirectorySummary>? syntheticRelocated = null
    )
    {
        var index = new Dictionary<string, DiskTreeNode>(StringComparer.OrdinalIgnoreCase);
        var junctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<DiskTreeNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            index[cur.FullPath] = cur;
            if (cur.IsRelocatedJunction)
                junctions.Add(cur.FullPath);
            foreach (var child in cur.Children)
                stack.Push(child);
        }

        lock (_treeLock)
        {
            _mftSnapshot = null;
            Root = root;
            RootPath = root.FullPath;
            Engine = DiskTreeScanEngine.NtfsMft;
            LastScanMilliseconds = 12;
            VolumeTotalBytes = volumeTotalBytes;
            VolumeFreeBytes = volumeFreeBytes;
            _nodeIndex.Clear();
            foreach (var kv in index)
                _nodeIndex[kv.Key] = kv.Value;
            _discoveredJunctionPaths.Clear();
            foreach (var jp in junctions)
                _discoveredJunctionPaths.Add(jp);
            _syntheticRelocatedOverride = syntheticRelocated is null ? null : [.. syntheticRelocated];
        }
    }

    public bool RefreshSubtree(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = NormalizeTreePath(path);
        if (!Directory.Exists(normalized) && !File.Exists(normalized))
            return RefreshAfterMutation(normalized, DiskTreeMutationKind.Deleted, cancellationToken);
        if (Directory.Exists(normalized) && FileSystemCleaner.IsReparsePoint(normalized))
            return RefreshAfterMutation(normalized, DiskTreeMutationKind.Relocated, cancellationToken);
        return RefreshAfterMutation(normalized, DiskTreeMutationKind.Restored, cancellationToken);
    }

    public List<DiskTreeNode> SearchDirectories(string[] terms, int maxResults = 150)
    {
        if (terms.Length == 0 || maxResults <= 0)
            return [];

        NtfsVolumeSnapshot? snapshot;
        lock (_treeLock)
        {
            if (Root is null)
                return [];
            snapshot = _mftSnapshot;
        }

        if (snapshot is not null)
        {
            var paths = snapshot.SearchDirectoryPaths(terms, maxResults);
            var matched = new List<DiskTreeNode>(paths.Count);
            lock (_treeLock)
            {
                foreach (var p in paths)
                {
                    if (EnsureNodeMaterializedLocked(p) is { } node)
                        matched.Add(node);
                }
            }
            return matched;
        }

        var results = new List<DiskTreeNode>();
        lock (_treeLock)
        {
            foreach (var node in _nodeIndex.Values)
            {
                if (!node.IsDirectory || ReferenceEquals(node, Root))
                    continue;
                var allMatch = true;
                for (var i = 0; i < terms.Length; i++)
                {
                    if (!node.FullPath.Contains(terms[i], StringComparison.OrdinalIgnoreCase))
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (allMatch)
                    results.Add(node);
            }
        }

        results.Sort(static (a, b) =>
        {
            var cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath);
        });
        if (results.Count > maxResults)
            results.RemoveRange(maxResults, results.Count - maxResults);
        return results;
    }

    public DiskTreeNode? FindNode(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var normalized = NormalizeTreePath(path);
        lock (_treeLock)
        {
            if (Root is null)
                return null;
            return EnsureNodeMaterializedLocked(normalized);
        }
    }

    /// <summary>
    ///     Returns a thread-safe snapshot of <paramref name="node" />'s child directory list under <c>_treeLock</c>.
    /// </summary>
    public List<DiskTreeNode> GetChildrenSnapshot(DiskTreeNode node, bool ensureLoaded = false)
    {
        lock (_treeLock)
        {
            if (ensureLoaded)
                EnsureChildrenLoadedLocked(node);
            return [.. node.Children];
        }
    }

    /// <summary>
    ///     Returns a thread-safe snapshot of <paramref name="node" />'s loaded direct files under <c>_treeLock</c>,
    ///     or <c>null</c> when direct files have not been enumerated yet.
    /// </summary>
    public List<DiskTreeNode>? GetDirectFilesSnapshot(DiskTreeNode node)
    {
        lock (_treeLock)
        {
            if (!node.DirectFilesLoaded)
                return null;
            return [.. node.DirectFiles];
        }
    }

    /// <summary>
    ///     Thread-safe check for whether <paramref name="node" /> has already loaded its direct files list.
    /// </summary>
    public bool IsDirectFilesLoaded(DiskTreeNode node)
    {
        lock (_treeLock)
            return node.DirectFilesLoaded;
    }

    /// <summary>
    ///     Thread-safe check for whether a directory node can be expanded in the UI tree.
    /// </summary>
    public bool CanNodeExpand(DiskTreeNode node)
    {
        lock (_treeLock)
        {
            return node.IsDirectory
                && !node.IsReparsePoint
                && (node.SubtreeDirCount > 0 || node.DirectFileCount > 0 || node.Children.Count > 0 || !node.ChildrenLoaded);
        }
    }

    /// <summary>
    ///     Resolves reparse target metadata for a single node if not already resolved.
    /// </summary>
    public void EnsureReparseTargetResolved(DiskTreeNode node)
    {
        if (node.IsReparsePoint)
            node.EnsureReparseTargetResolved(_recordStore);
    }

    /// <summary>
    ///     Returns child directories (and optionally lazily enumerated direct files) under <paramref name="path" />,
    ///     sorted by size descending. Resolves reparse targets lazily for returned reparse entries.
    /// </summary>
    public List<DiskTreeNode> GetChildren(
        string path,
        bool includeDirectFiles = true,
        int? limit = null,
        CancellationToken cancellationToken = default
    )
    {
        var normalized = NormalizeTreePath(path);
        DiskTreeNode? node;
        List<DiskTreeNode> dirs;
        lock (_treeLock)
        {
            node = EnsureNodeMaterializedLocked(normalized);
            if (node is null || !node.IsDirectory)
                return [];

            EnsureChildrenLoadedLocked(node);
            dirs = [.. node.Children];
        }

        List<DiskTreeNode> files = [];
        if (includeDirectFiles && !node.IsReparsePoint)
        {
            EnsureDirectFilesLoaded(node, cancellationToken);
            lock (_treeLock)
                files = [.. node.DirectFiles];
        }

        var combined = new List<DiskTreeNode>(dirs.Count + files.Count);
        combined.AddRange(dirs);
        combined.AddRange(files);
        combined.Sort(static (a, b) =>
        {
            var cmp = b.SizeBytes.CompareTo(a.SizeBytes);
            if (cmp != 0) return cmp;
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        if (limit is > 0 && combined.Count > limit.Value)
            combined.RemoveRange(limit.Value, combined.Count - limit.Value);

        foreach (var child in combined)
        {
            if (child.IsReparsePoint)
                child.EnsureReparseTargetResolved(_recordStore);
        }

        return combined;
    }

    /// <summary>
    ///     Returns a consolidated inventory of relocated directories: all records persisted in
    ///     <see cref="IRelocationRecordStore" /> plus any live cross-drive junctions discovered during scan.
    /// </summary>
    public List<RelocatedDirectorySummary> GetRelocatedDirectories(string? scopeRootOverride = null)
    {
        string scopeRoot;
        lock (_treeLock)
        {
            if (_syntheticRelocatedOverride is { } synthetic)
                return [.. synthetic];
            scopeRoot = RootPath;
        }

        if (string.IsNullOrEmpty(scopeRoot) && !string.IsNullOrWhiteSpace(scopeRootOverride))
            scopeRoot = NormalizeTreePath(scopeRootOverride);

        var managedRecords = _recordStore.GetAll();
        var map = new Dictionary<string, RelocatedDirectorySummary>(StringComparer.OrdinalIgnoreCase);

        foreach (var rec in managedRecords)
        {
            if (string.IsNullOrWhiteSpace(rec.SourcePath))
                continue;
            var src = DirectoryJunction.NormalizeDisplayPath(rec.SourcePath);
            if (!string.IsNullOrEmpty(scopeRoot) && !IsInsideOrEqual(src, scopeRoot))
                continue;
            var liveTarget = DirectoryJunction.TryGetTarget(src);
            var effectiveTarget = !string.IsNullOrWhiteSpace(liveTarget)
                ? liveTarget
                : DirectoryJunction.NormalizeDisplayPath(rec.TargetPath);
            var linkExists = liveTarget is not null;
            var targetExists = !string.IsNullOrWhiteSpace(effectiveTarget) && Directory.Exists(effectiveTarget);
            map[src] = new RelocatedDirectorySummary(
                src,
                effectiveTarget,
                IsManaged: true,
                LinkExists: linkExists,
                TargetExists: targetExists,
                LastKnownBytes: rec.LastKnownBytes,
                RelocatedAtUtc: rec.RelocatedAtUtc
            );
        }

        string[] discovered;
        lock (_treeLock)
            discovered = [.. _discoveredJunctionPaths];

        foreach (var juncPath in discovered)
        {
            if (map.ContainsKey(juncPath))
                continue;
            if (!string.IsNullOrEmpty(scopeRoot) && !IsInsideOrEqual(juncPath, scopeRoot))
                continue;

            var target = DirectoryJunction.TryGetTarget(juncPath);
            if (string.IsNullOrWhiteSpace(target))
                continue;

            var srcRoot = Path.GetPathRoot(juncPath);
            var tgtRoot = Path.GetPathRoot(target);
            if (string.IsNullOrEmpty(srcRoot) || string.IsNullOrEmpty(tgtRoot)
                || string.Equals(srcRoot, tgtRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            map[juncPath] = new RelocatedDirectorySummary(
                juncPath,
                target,
                IsManaged: false,
                LinkExists: true,
                TargetExists: Directory.Exists(target),
                LastKnownBytes: 0,
                RelocatedAtUtc: null
            );
        }

        return map.Values
            .OrderByDescending(r => r.IsManaged)
            .ThenBy(r => r.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    ///     Performs an <c>O(Depth)</c> incremental refresh of the tree after a delete, relocate,
    ///     restore, or retarget at <paramref name="affectedPath" />, updating the target node and
    ///     propagating exact byte/file/directory deltas all the way up to <see cref="Root" />.
    /// </summary>
    public bool RefreshAfterMutation(
        string affectedPath,
        DiskTreeMutationKind mutationKind,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(affectedPath))
            return false;

        var normalized = NormalizeTreePath(affectedPath);
        var parentPath = Path.GetDirectoryName(normalized);
        var parentNormalized = parentPath is not null ? NormalizeTreePath(parentPath) : null;

        if (mutationKind == DiskTreeMutationKind.Deleted)
        {
            string? measureParentPath = null;
            string currentRootPath;
            var mutatedInLock = false;

            lock (_treeLock)
            {
                if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                    return false;
                currentRootPath = RootPath;

                var parentNode = parentNormalized is not null ? EnsureNodeMaterializedLocked(parentNormalized) : null;
                if (parentNode is not null)
                    EnsureChildrenLoadedLocked(parentNode);

                _nodeIndex.TryGetValue(normalized, out var existingNode);

                // Handle direct file deletion when the node is not a directory node.
                if (existingNode is null && parentNode is not null)
                {
                    var fileIndex = parentNode.DirectFilesLoaded
                        ? parentNode.DirectFiles.FindIndex(f => string.Equals(f.FullPath, normalized, StringComparison.OrdinalIgnoreCase))
                        : -1;
                    if (fileIndex >= 0)
                    {
                        var fileNode = parentNode.DirectFiles[fileIndex];
                        parentNode.DirectFiles.RemoveAt(fileIndex);
                        parentNode.DirectFileBytes = Math.Max(0, parentNode.DirectFileBytes - fileNode.SizeBytes);
                        parentNode.DirectFileCount = Math.Max(0, parentNode.DirectFileCount - 1);
                        PropagateDeltasUpwardLocked(parentNode, -fileNode.SizeBytes, -1, 0);
                        mutatedInLock = true;
                    }
                    else
                    {
                        // File list was not loaded yet; release _treeLock before disk I/O.
                        measureParentPath = parentNode.FullPath;
                    }
                }
                else
                {
                    _discoveredJunctionPaths.Remove(normalized);
                    if (existingNode is null)
                        return false;

                    var oldBytes = existingNode.SizeBytes;
                    var oldFiles = existingNode.SubtreeFileCount;
                    var oldDirs = existingNode.SubtreeDirCount + 1; // +1 for the removed directory itself

                    RemoveSubtreeFromIndexLocked(existingNode);
                    parentNode?.Children.Remove(existingNode);

                    if (parentNode is not null)
                        PropagateDeltasUpwardLocked(parentNode, -oldBytes, -oldFiles, -oldDirs);

                    mutatedInLock = true;
                }
            }

            if (measureParentPath is not null)
            {
                var (newDirectBytes, newDirectCount, _) = MeasureDirectFilesOnly(measureParentPath, cancellationToken);
                var volSpace = TryReadVolumeSpace(currentRootPath);

                lock (_treeLock)
                {
                    if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                        return false;
                    var parentNode = parentNormalized is not null ? EnsureNodeMaterializedLocked(parentNormalized) : null;
                    if (parentNode is null)
                        return false;

                    var deltaBytes = newDirectBytes - parentNode.DirectFileBytes;
                    var deltaFiles = newDirectCount - parentNode.DirectFileCount;
                    parentNode.DirectFileBytes = newDirectBytes;
                    parentNode.DirectFileCount = newDirectCount;
                    parentNode.DirectFilesLoaded = false;
                    PropagateDeltasUpwardLocked(parentNode, deltaBytes, deltaFiles, 0);
                    ApplyVolumeSpaceLocked(volSpace);
                    return true;
                }
            }

            if (mutatedInLock)
            {
                var volSpace = TryReadVolumeSpace(currentRootPath);
                lock (_treeLock)
                    ApplyVolumeSpaceLocked(volSpace);
                return true;
            }

            return false;
        }

        if (mutationKind is DiskTreeMutationKind.Relocated or DiskTreeMutationKind.Retargeted)
        {
            string currentRootPath;
            lock (_treeLock)
            {
                if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                    return false;
                currentRootPath = RootPath;
            }

            // Perform filesystem queries outside _treeLock.
            var hasReparseInfo = DirectoryJunction.TryGetReparsePointInfo(normalized, out var repInfo);
            var liveTarget = DirectoryJunction.TryGetTarget(normalized);
            var isManaged = _recordStore.ContainsSource(normalized);
            var volSpace = TryReadVolumeSpace(currentRootPath);

            lock (_treeLock)
            {
                if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                    return false;

                var parentNode = parentNormalized is not null ? EnsureNodeMaterializedLocked(parentNormalized) : null;
                if (parentNode is not null)
                    EnsureChildrenLoadedLocked(parentNode);

                _nodeIndex.TryGetValue(normalized, out var existingNode);

                if (liveTarget is not null)
                    _discoveredJunctionPaths.Add(normalized);

                if (existingNode is null && parentNode is not null)
                {
                    existingNode = new DiskTreeNode(Path.GetFileName(normalized), normalized, isDirectory: true, parentNode);
                    parentNode.Children.Add(existingNode);
                    _nodeIndex[normalized] = existingNode;
                    PropagateDeltasUpwardLocked(parentNode, 0, 0, +1);
                }

                if (existingNode is null)
                    return false;

                var deltaBytes = -existingNode.SizeBytes;
                var deltaFiles = -existingNode.SubtreeFileCount;
                var deltaDirs = -existingNode.SubtreeDirCount;

                foreach (var child in existingNode.Children)
                    RemoveSubtreeFromIndexLocked(child);
                existingNode.Children.Clear();
                existingNode.ChildrenLoaded = true;
                existingNode.DirectFiles.Clear();
                existingNode.DirectFilesLoaded = true;

                existingNode.SizeBytes = 0;
                existingNode.DirectFileBytes = 0;
                existingNode.DirectFileCount = 0;
                existingNode.SubtreeFileCount = 0;
                existingNode.SubtreeDirCount = 0;
                existingNode.IsReparsePoint = true;
                existingNode.ReparseTag = hasReparseInfo ? repInfo.Tag : DirectoryJunction.IoReparseTagMountPoint;
                existingNode.IsCloudPlaceholder = hasReparseInfo && repInfo.IsCloudPlaceholder;
                existingNode.ReparseTarget = hasReparseInfo ? repInfo.EffectiveTarget : liveTarget;
                existingNode.ReparseTargetResolved = true;
                if (hasReparseInfo && repInfo.IsMountPoint && !repInfo.IsVolumeMountPoint && !string.IsNullOrWhiteSpace(existingNode.ReparseTarget))
                {
                    var srcRoot = Path.GetPathRoot(normalized);
                    var tgtRoot = Path.GetPathRoot(existingNode.ReparseTarget);
                    var crossDrive = !string.IsNullOrEmpty(srcRoot)
                        && !string.IsNullOrEmpty(tgtRoot)
                        && !string.Equals(srcRoot, tgtRoot, StringComparison.OrdinalIgnoreCase);
                    existingNode.IsManagedRelocation = isManaged;
                    existingNode.IsRelocatedJunction = isManaged || crossDrive;
                }
                else
                {
                    existingNode.IsManagedRelocation = isManaged;
                    existingNode.IsRelocatedJunction = isManaged;
                }

                if (parentNode is not null)
                {
                    parentNode.SortChildrenBySize();
                    PropagateDeltasUpwardLocked(parentNode, deltaBytes, deltaFiles, deltaDirs);
                }

                ApplyVolumeSpaceLocked(volSpace);
                return true;
            }
        }

        if (mutationKind == DiskTreeMutationKind.Restored)
        {
            string currentRootPath;
            lock (_treeLock)
            {
                if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                    return false;
                currentRootPath = RootPath;
            }

            // Perform synchronous subtree scan and DriveInfo read completely outside _treeLock.
            var freshIndex = new Dictionary<string, DiskTreeNode>(StringComparer.OrdinalIgnoreCase);
            var freshJunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rebuilt = ScanWin32Parallel(normalized, freshIndex, freshJunctions, progress: null, cancellationToken);
            var volSpace = TryReadVolumeSpace(currentRootPath);

            lock (_treeLock)
            {
                if (Root is null || !IsInsideOrEqual(normalized, RootPath))
                    return false;

                var parentNode = parentNormalized is not null ? EnsureNodeMaterializedLocked(parentNormalized) : null;
                if (parentNode is not null)
                    EnsureChildrenLoadedLocked(parentNode);

                _nodeIndex.TryGetValue(normalized, out var existingNode);
                _discoveredJunctionPaths.Remove(normalized);

                var oldBytes = existingNode?.SizeBytes ?? 0;
                var oldFiles = existingNode?.SubtreeFileCount ?? 0;
                var oldDirs = existingNode is not null ? existingNode.SubtreeDirCount : -1;

                if (existingNode is not null)
                {
                    RemoveSubtreeFromIndexLocked(existingNode);
                    parentNode?.Children.Remove(existingNode);
                }

                rebuilt.Parent = parentNode;

                foreach (var kv in freshIndex)
                    _nodeIndex[kv.Key] = kv.Value;
                foreach (var jp in freshJunctions)
                    _discoveredJunctionPaths.Add(jp);

                if (parentNode is not null)
                {
                    parentNode.Children.Add(rebuilt);
                    parentNode.SortChildrenBySize();

                    var deltaBytes = rebuilt.SizeBytes - oldBytes;
                    var deltaFiles = rebuilt.SubtreeFileCount - oldFiles;
                    var deltaDirs = oldDirs < 0 ? rebuilt.SubtreeDirCount + 1 : rebuilt.SubtreeDirCount - oldDirs;
                    PropagateDeltasUpwardLocked(parentNode, deltaBytes, deltaFiles, deltaDirs);
                }
                else if (string.Equals(normalized, RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    Root = rebuilt;
                }

                ApplyVolumeSpaceLocked(volSpace);
                return true;
            }
        }

        return false;
    }

    private static (long TotalBytes, long FreeBytes)? TryReadVolumeSpace(string rootPath)
    {
        try
        {
            var root = Path.GetPathRoot(rootPath);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                    return (di.TotalSize, di.AvailableFreeSpace);
            }
        }
        catch
        {
            // Best effort.
        }
        return null;
    }

    private void ApplyVolumeSpaceLocked((long TotalBytes, long FreeBytes)? space)
    {
        if (space is { } s)
        {
            VolumeTotalBytes = s.TotalBytes;
            VolumeFreeBytes = s.FreeBytes;
        }
    }

    private void PropagateDeltasUpwardLocked(DiskTreeNode startParent, long deltaBytes, int deltaFiles, int deltaDirs)
    {
        var cur = startParent;
        while (cur is not null)
        {
            cur.SizeBytes = Math.Max(0, cur.SizeBytes + deltaBytes);
            cur.SubtreeFileCount = Math.Max(0, cur.SubtreeFileCount + deltaFiles);
            cur.SubtreeDirCount = Math.Max(0, cur.SubtreeDirCount + deltaDirs);
            cur.Parent?.SortChildrenBySize();
            cur = cur.Parent;
        }
    }

    private void RemoveSubtreeFromIndexLocked(DiskTreeNode node)
    {
        var stack = new Stack<DiskTreeNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            _nodeIndex.Remove(cur.FullPath);
            foreach (var child in cur.Children)
                stack.Push(child);
        }
    }

    private DiskTreeNode? EnsureNodeMaterializedLocked(string normalizedPath)
    {
        if (Root is null)
            return null;
        if (_nodeIndex.TryGetValue(normalizedPath, out var cached))
            return cached;
        if (!IsInsideOrEqual(normalizedPath, RootPath))
            return null;

        var relative = normalizedPath.Length <= RootPath.Length
            ? ""
            : normalizedPath[RootPath.Length..].TrimStart('\\');
        if (relative.Length == 0)
            return Root;

        var cur = Root;
        var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            EnsureChildrenLoadedLocked(cur);
            var next = cur.Children.FirstOrDefault(c => string.Equals(c.Name, seg, StringComparison.OrdinalIgnoreCase));
            if (next is null)
                return null;
            cur = next;
        }

        return cur;
    }

    private void EnsureChildrenLoadedLocked(DiskTreeNode node)
    {
        if (node.ChildrenLoaded || node.IsReparsePoint)
            return;

        if (_mftSnapshot is not null && node.Frn >= 0)
        {
            LoadChildrenFromMft(node, _mftSnapshot, _nodeIndex);
            return;
        }

        node.ChildrenLoaded = true;
    }

    private static void LoadChildrenFromMft(
        DiskTreeNode parent,
        NtfsVolumeSnapshot snapshot,
        Dictionary<string, DiskTreeNode> index
    )
    {
        if (parent.ChildrenLoaded)
            return;

        var entries = new List<NtfsDirectoryEntry>();
        snapshot.GetChildDirectoriesByFrn(parent.Frn, entries);

        foreach (var entry in entries)
        {
            var childPath = parent.FullPath.EndsWith('\\')
                ? parent.FullPath + entry.Name
                : string.Concat(parent.FullPath, "\\", entry.Name);
            var child = CreateNodeFromMftEntry(entry, childPath, parent);
            parent.Children.Add(child);
            index[childPath] = child;
        }

        parent.SortChildrenBySize();
        parent.ChildrenLoaded = true;
    }

    private static DiskTreeNode CreateNodeFromMftEntry(NtfsDirectoryEntry entry, string fullPath, DiskTreeNode? parent)
    {
        var isCloud = DirectoryJunction.IsCloudReparseTag(entry.ReparseTag);
        return new DiskTreeNode(entry.Name, fullPath, isDirectory: true, parent)
        {
            Frn = entry.Frn,
            SizeBytes = entry.SubtreeBytes,
            DirectFileBytes = entry.DirectFileBytes,
            DirectFileCount = entry.DirectFileCount,
            SubtreeFileCount = entry.SubtreeFileCount,
            SubtreeDirCount = entry.SubtreeDirCount,
            IsReparsePoint = entry.IsNameSurrogateReparse,
            ReparseTag = entry.ReparseTag,
            IsCloudPlaceholder = isCloud,
            ChildrenLoaded = entry.IsNameSurrogateReparse,
        };
    }

    private void EnsureDirectFilesLoaded(DiskTreeNode node, CancellationToken cancellationToken)
    {
        lock (_treeLock)
        {
            if (node.DirectFilesLoaded)
                return;
        }

        var (_, _, files) = MeasureDirectFilesOnly(node.FullPath, cancellationToken, parent: node);

        lock (_treeLock)
        {
            if (node.DirectFilesLoaded)
                return;
            node.DirectFiles.Clear();
            node.DirectFiles.AddRange(files);
            node.SortDirectFilesBySize();
            node.DirectFilesLoaded = true;
        }
    }

    private static unsafe (long DirectBytes, int DirectCount, List<DiskTreeNode> Files) MeasureDirectFilesOnly(
        string directoryPath,
        CancellationToken cancellationToken,
        DiskTreeNode? parent = null
    )
    {
        var files = new List<DiskTreeNode>();
        long totalBytes = 0;
        var count = 0;

        var extDir = FastFileOperations.ToExtendedPath(directoryPath);
        var pattern = FastFileOperations.JoinChild(extDir, "*");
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
            return (0, 0, files);

        try
        {
            var idx = 0;
            do
            {
                if ((idx++ & 63) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                if (findData.cFileName[0] == 0 || IsDotOrDotDot(findData.cFileName))
                    continue;

                var attrs = findData.dwFileAttributes;
                if ((attrs & FileAttributeDirectory) != 0)
                    continue;

                var name = new string((char*)findData.cFileName);
                var isReparse = (attrs & FileAttributeReparsePoint) != 0;
                var reparseTag = isReparse ? findData.dwReserved0 : 0u;
                var isNameSurrogate = isReparse && (reparseTag & ReparseTagNameSurrogateBit) != 0;
                var isCloud = (isReparse && DirectoryJunction.IsCloudReparseTag(reparseTag))
                    || (attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0;
                var isDehydrated = isCloud
                    && (attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen | FileAttributeOffline)) != 0;

                long size = isNameSurrogate || isDehydrated
                    ? 0L
                    : (((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow);

                var fullPath = directoryPath.EndsWith('\\')
                    ? directoryPath + name
                    : string.Concat(directoryPath, "\\", name);

                var node = new DiskTreeNode(name, fullPath, isDirectory: false, parent)
                {
                    SizeBytes = size,
                    IsReparsePoint = isNameSurrogate,
                    ReparseTag = reparseTag,
                    IsCloudPlaceholder = isCloud,
                    ChildrenLoaded = true,
                    DirectFilesLoaded = true,
                };
                files.Add(node);
                if (!isNameSurrogate)
                {
                    totalBytes += size;
                    count++;
                }
            }
            while (FindNextFileW(handle, &findData));
        }
        finally
        {
            FindClose(handle);
        }

        return (totalBytes, count, files);
    }

    /// <summary>
    ///     Parallel Win32 fallback tree scanner used when NTFS <c>$MFT</c> direct access is unavailable
    ///     (non-NTFS drive, missing elevation, or scanning a custom subtree).
    ///     Marks inaccessible directories <see cref="DiskTreeNode.IsAccessDenied" /> and continues cleanly.
    /// </summary>
    private static DiskTreeNode ScanWin32Parallel(
        string rootPath,
        Dictionary<string, DiskTreeNode> nodeIndex,
        HashSet<string> discoveredJunctions,
        IProgress<DiskTreeScanProgress>? progress,
        CancellationToken cancellationToken
    )
    {
        var rootName = rootPath.Length <= 3 ? rootPath : Path.GetFileName(rootPath);
        var rootNode = new DiskTreeNode(rootName, rootPath, isDirectory: true, parent: null);
        var concurrentIndex = new ConcurrentDictionary<string, DiskTreeNode>(StringComparer.OrdinalIgnoreCase);
        var junctionBag = new ConcurrentBag<string>();
        concurrentIndex[rootPath] = rootNode;

        var concurrency = FastFileOperations.GetScanConcurrency(rootPath);
        var workStack = new ConcurrentStack<DiskTreeNode>();
        using var workAvailable = new SemaphoreSlim(0);
        var activeWork = 1;
        workStack.Push(rootNode);
        workAvailable.Release();

        var scannedDirs = 0;
        var scannedFiles = 0;
        long scannedBytes = 0;
        var lastProgressTick = Environment.TickCount64;
        var cancelled = 0;

        void MaybeReportProgress()
        {
            if (progress is null)
                return;
            var now = Environment.TickCount64;
            var prev = Volatile.Read(ref lastProgressTick);
            if (now - prev >= 120 && Interlocked.CompareExchange(ref lastProgressTick, now, prev) == prev)
            {
                progress.Report(new DiskTreeScanProgress(
                    Volatile.Read(ref scannedDirs),
                    Volatile.Read(ref scannedFiles),
                    Volatile.Read(ref scannedBytes)
                ));
            }
        }

        unsafe void ScanDirectory(DiskTreeNode dirNode)
        {
            var dirExt = FastFileOperations.ToExtendedPath(dirNode.FullPath);
            var pattern = FastFileOperations.JoinChild(dirExt, "*");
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
                if (err == ErrorAccessDenied)
                    dirNode.IsAccessDenied = true;
                dirNode.ChildrenLoaded = true;
                Interlocked.Increment(ref scannedDirs);
                return;
            }

            long directBytes = 0;
            var directCount = 0;
            var localChildren = new List<DiskTreeNode>();
            var entryIndex = 0;

            try
            {
                do
                {
                    if ((entryIndex++ & 63) == 0)
                        cancellationToken.ThrowIfCancellationRequested();

                    if (findData.cFileName[0] == 0 || IsDotOrDotDot(findData.cFileName))
                        continue;

                    var attrs = findData.dwFileAttributes;
                    var isDir = (attrs & FileAttributeDirectory) != 0;
                    var isReparse = (attrs & FileAttributeReparsePoint) != 0;
                    var reparseTag = isReparse ? findData.dwReserved0 : 0u;
                    var isNameSurrogate = isReparse && (reparseTag & ReparseTagNameSurrogateBit) != 0;
                    var isCloud = (isReparse && DirectoryJunction.IsCloudReparseTag(reparseTag))
                        || (attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen)) != 0;
                    var name = new string((char*)findData.cFileName);

                    if (isDir)
                    {
                        var childPath = dirNode.FullPath.EndsWith('\\')
                            ? dirNode.FullPath + name
                            : string.Concat(dirNode.FullPath, "\\", name);

                        var child = new DiskTreeNode(name, childPath, isDirectory: true, dirNode)
                        {
                            IsReparsePoint = isNameSurrogate,
                            ReparseTag = reparseTag,
                            IsCloudPlaceholder = isCloud,
                            ChildrenLoaded = isNameSurrogate,
                        };
                        localChildren.Add(child);
                        concurrentIndex[childPath] = child;

                        if (isNameSurrogate)
                        {
                            if (reparseTag == DirectoryJunction.IoReparseTagMountPoint)
                                junctionBag.Add(childPath);
                        }
                        else
                        {
                            Interlocked.Increment(ref activeWork);
                            workStack.Push(child);
                            workAvailable.Release();
                        }
                    }
                    else
                    {
                        if (isNameSurrogate)
                            continue;

                        var isDehydrated = isCloud
                            && (attrs & (FileAttributeRecallOnDataAccess | FileAttributeRecallOnOpen | FileAttributeOffline)) != 0;
                        long len = isDehydrated ? 0L : (((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow);
                        directBytes += len;
                        directCount++;
                    }
                }
                while (FindNextFileW(handle, &findData));
            }
            finally
            {
                FindClose(handle);
            }

            dirNode.DirectFileBytes = directBytes;
            dirNode.DirectFileCount = directCount;
            dirNode.Children.AddRange(localChildren);
            dirNode.ChildrenLoaded = true;

            Interlocked.Increment(ref scannedDirs);
            if (directCount > 0)
                Interlocked.Add(ref scannedFiles, directCount);
            if (directBytes > 0)
                Interlocked.Add(ref scannedBytes, directBytes);
            MaybeReportProgress();
        }

        Parallel.For(
            0,
            concurrency,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            _ =>
            {
                while (Volatile.Read(ref cancelled) == 0)
                {
                    if (!workStack.TryPop(out var dir))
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
                        cancellationToken.ThrowIfCancellationRequested();
                        ScanDirectory(dir);
                    }
                    catch (OperationCanceledException)
                    {
                        Interlocked.Exchange(ref cancelled, 1);
                        workAvailable.Release(concurrency);
                        break;
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref activeWork) == 0)
                            workAvailable.Release(concurrency);
                    }
                }
            }
        );

        if (Volatile.Read(ref cancelled) != 0 || cancellationToken.IsCancellationRequested)
            cancellationToken.ThrowIfCancellationRequested();

        // Bottom-up iterative post-order aggregation of SizeBytes / SubtreeFileCount / SubtreeDirCount.
        AggregateBottomUp(rootNode);

        foreach (var kv in concurrentIndex)
            nodeIndex[kv.Key] = kv.Value;
        foreach (var jp in junctionBag)
            discoveredJunctions.Add(jp);

        progress?.Report(new DiskTreeScanProgress(rootNode.SubtreeDirCount + 1, rootNode.SubtreeFileCount, rootNode.SizeBytes));
        return rootNode;
    }

    private static void AggregateBottomUp(DiskTreeNode root)
    {
        var visitStack = new Stack<(DiskTreeNode Node, bool Expanded)>();
        visitStack.Push((root, false));
        while (visitStack.Count > 0)
        {
            var (node, expanded) = visitStack.Pop();
            if (!expanded)
            {
                visitStack.Push((node, true));
                foreach (var child in node.Children)
                {
                    if (!child.IsReparsePoint)
                        visitStack.Push((child, false));
                }
            }
            else
            {
                long totalBytes = node.DirectFileBytes;
                int totalFiles = node.DirectFileCount;
                int totalDirs = 0;
                foreach (var child in node.Children)
                {
                    totalBytes += child.SizeBytes;
                    totalFiles += child.SubtreeFileCount;
                    totalDirs += child.SubtreeDirCount + 1;
                }
                node.SizeBytes = totalBytes;
                node.SubtreeFileCount = totalFiles;
                node.SubtreeDirCount = totalDirs;
                node.SortChildrenBySize();
            }
        }
    }

    private static string NormalizeTreePath(string path)
    {
        var full = DirectoryJunction.NormalizeDisplayPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root)
            && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return root;
        return full;
    }

    private static bool IsInsideOrEqual(string candidate, string root)
    {
        if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = root.EndsWith('\\') ? root : root + "\\";
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool IsDotOrDotDot(ushort* name) =>
        name[0] == '.' && (name[1] == 0 || (name[1] == '.' && name[2] == 0));

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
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
        public fixed ushort cFileName[260];
        public fixed ushort cAlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial IntPtr FindFirstFileExW(
        string lpFileName,
        int fInfoLevelId,
        WIN32_FIND_DATAW* lpFindFileData,
        int fSearchOp,
        IntPtr lpSearchFilter,
        uint dwAdditionalFlags
    );

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool FindNextFileW(IntPtr hFindFile, WIN32_FIND_DATAW* lpFindFileData);

    [LibraryImport("kernel32.dll", EntryPoint = "FindClose", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(IntPtr hFindFile);
}
