using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer.Views;

public enum DiskSpaceSubViewMode
{
    Cleanup = 0,
    Tree = 1,
}

public enum DiskTreeRowKind
{
    Directory = 0,
    DirectFilesBucket = 1,
    File = 2,
}

internal static class DiskTreeLocalizationHelper
{
    private static bool IsMissingLocalization(string localized, string key) =>
        string.IsNullOrEmpty(localized)
        || string.Equals(localized, key, StringComparison.Ordinal)
        || localized.EndsWith(":" + key, StringComparison.Ordinal);

    public static string LocalizeGuardReason(string reasonCode, string? fallback = null)
    {
        var key = "DiskTreeGuard" + reasonCode;
        var localized = Localizer.Get(key);
        if (!IsMissingLocalization(localized, key))
            return localized;
        return string.IsNullOrWhiteSpace(fallback) ? reasonCode : fallback;
    }

    public static IReadOnlyList<string> LocalizeGuardReasons(DiskPathGuardResult guard)
    {
        var result = new List<string>();
        var primary = LocalizeGuardReason(guard.ReasonCode, guard.Reasons.FirstOrDefault());
        if (!string.IsNullOrWhiteSpace(primary))
            result.Add(primary);

        if (guard.LockingProcesses.Count > 0
            && !string.Equals(guard.ReasonCode, "LockedByProcess", StringComparison.Ordinal))
        {
            result.Add(LocalizeGuardReason("LockedByProcess"));
        }

        if (guard.MatchingServices.Count > 0
            && !string.Equals(guard.ReasonCode, "RegisteredServiceBinary", StringComparison.Ordinal))
        {
            result.Add(LocalizeGuardReason("RegisteredServiceBinary"));
        }

        return result;
    }

    public static string LocalizeDedicatedItemName(RelocationRouteInfo route)
    {
        if (string.IsNullOrWhiteSpace(route.DedicatedItemNameKey))
            return route.DedicatedKind ?? "";

        if (route.Route == RelocationRouteKind.DedicatedWsl)
        {
            var distro = route.DedicatedKind;
            if (string.IsNullOrWhiteSpace(distro))
                return "WSL";
            return distro.Equals("docker-desktop-data", StringComparison.OrdinalIgnoreCase)
                ? $"Docker Desktop · {distro}"
                : $"WSL · {distro}";
        }

        var localized = Localizer.Get(route.DedicatedItemNameKey);
        return IsMissingLocalization(localized, route.DedicatedItemNameKey)
            ? route.DedicatedKind ?? route.DedicatedItemNameKey
            : localized;
    }

    public static List<string> LocalizePlanValidationErrors(
        DiskTreeOperationPlan plan,
        bool omitWslError = false,
        bool omitSpaceError = false
    )
    {
        var result = new List<string>(plan.ValidationErrors.Count);
        foreach (var err in plan.ValidationErrors)
        {
            if (string.IsNullOrWhiteSpace(err))
                continue;
            if (omitWslError && err.Contains("WSL", StringComparison.OrdinalIgnoreCase))
                continue;
            if (omitSpaceError && err.StartsWith("Insufficient space", StringComparison.OrdinalIgnoreCase))
                continue;

            var localized = LocalizePlanValidationError(plan, err);
            if (!string.IsNullOrWhiteSpace(localized)
                && !result.Exists(existing => string.Equals(existing, localized, StringComparison.Ordinal)))
            {
                result.Add(localized);
            }
        }
        return result;
    }

    private static string LocalizePlanValidationError(DiskTreeOperationPlan plan, string err)
    {
        static string FormatKey(string key, params object[] args)
        {
            var template = Localizer.Get(key);
            return IsMissingLocalization(template, key)
                ? ""
                : (args.Length == 0 ? template : string.Format(template, args));
        }

        static bool TryExtractSuffix(string text, string prefix, out string suffix)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                suffix = text[prefix.Length..].Trim();
                return true;
            }
            suffix = "";
            return false;
        }

        if (err.StartsWith("Blocked (Tier 0 - ", StringComparison.OrdinalIgnoreCase))
            return LocalizeGuardReason(plan.Guard.ReasonCode, err);

        if (err.StartsWith("Insufficient space", StringComparison.OrdinalIgnoreCase)
            && plan.RequiredBytes > 0 && plan.AvailableBytes > 0)
        {
            var hint = FormatKey("DiskTreeInsufficientSpaceHint", ByteSize.Format(plan.RequiredBytes), ByteSize.Format(plan.AvailableBytes));
            if (!string.IsNullOrEmpty(hint))
                return hint;
        }

        if (TryExtractSuffix(err, "Source path does not exist: ", out var missingSource))
            return OrFallback(FormatKey("DiskTreeValidationSourceNotFound", missingSource), err);

        if (string.Equals(err, "Only directories can be relocated.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationOnlyDirRelocate"), err);

        if (TryExtractSuffix(err, "Source directory is a reparse point and cannot be relocated: ", out var reparseSource))
            return OrFallback(FormatKey("DiskTreeValidationSourceReparse", reparseSource), err);

        if (string.Equals(err, "A valid target drive is required for relocation.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationNoTargetDrive"), err);

        if (err.StartsWith("Target path is protected (Tier 0 - ", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationTargetProtected"), err);

        if (TryExtractSuffix(err, "Target path already exists as a file: ", out var targetFile))
            return OrFallback(FormatKey("DiskTreeValidationTargetIsFile", targetFile), err);

        if (TryExtractSuffix(err, "Target path is an existing reparse point: ", out var targetReparse))
            return OrFallback(FormatKey("DiskTreeValidationTargetIsReparse", targetReparse), err);

        if (TryExtractSuffix(err, "Target directory already exists and is not empty: ", out var targetNotEmpty))
            return OrFallback(FormatKey("DiskTreeValidationTargetNotEmpty", targetNotEmpty), err);

        if (string.Equals(err, "Source path is not a relocated junction.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationNotRelocatedJunction"), err);

        if (TryExtractSuffix(err, "Relocated user folder directory does not exist: ", out var missingUserTarget)
            || TryExtractSuffix(err, "Relocated target directory does not exist: ", out missingUserTarget))
            return OrFallback(FormatKey("DiskTreeValidationRelocatedTargetMissing", missingUserTarget), err);

        if (TryExtractSuffix(err, "Volume mount point cannot be deleted: ", out var volumeMount))
            return OrFallback(FormatKey("DiskTreeValidationVolumeMountPointDelete", volumeMount), err);

        if (err.StartsWith("Junction target is protected (Tier 0 - ", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationJunctionTargetProtected"), err);

        if (TryExtractSuffix(err, "Pending backup directory exists from an earlier interrupted operation: ", out var backupPath))
            return OrFallback(FormatKey("DiskTreeValidationPendingBackup", backupPath), err);

        if (string.Equals(err, "Source and target paths cannot be the same.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationSameSourceAndTarget"), err);

        if (string.Equals(err, "Target directory cannot be inside the source directory.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationTargetInsideSource"), err);

        if (string.Equals(err, "Source directory cannot be inside the target directory.", StringComparison.OrdinalIgnoreCase))
            return OrFallback(FormatKey("DiskTreeValidationSourceInsideTarget"), err);

        if (TryExtractSuffix(err, "Source drive ", out var srcDriveRest))
        {
            var spaceIdx = srcDriveRest.IndexOf(' ');
            var driveName = spaceIdx > 0 ? srcDriveRest[..spaceIdx] : srcDriveRest;
            if (srcDriveRest.Contains("is not ready", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationSourceDriveNotReady", driveName), err);
            if (srcDriveRest.Contains("is not a fixed drive", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationSourceDriveNotFixed", driveName), err);
            if (srcDriveRest.Contains("must be NTFS", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationSourceDriveNotNtfs", driveName), err);
        }

        if (TryExtractSuffix(err, "Target drive ", out var driveRest))
        {
            var spaceIdx = driveRest.IndexOf(' ');
            var driveName = spaceIdx > 0 ? driveRest[..spaceIdx] : driveRest;
            if (driveRest.Contains("is not ready", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationTargetDriveNotReady", driveName), err);
            if (driveRest.Contains("is not a fixed drive", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationTargetDriveNotFixed", driveName), err);
            if (driveRest.Contains("must be NTFS", StringComparison.OrdinalIgnoreCase))
                return OrFallback(FormatKey("DiskTreeValidationTargetDriveNotNtfs", driveName), err);
        }

        return err;

        static string OrFallback(string localized, string fallback) =>
            string.IsNullOrEmpty(localized) ? fallback : localized;
    }

    public static string FormatSharePercent(double share)
    {
        var pct = Math.Clamp(share * 100.0, 0.0, 100.0);
        if (pct <= 0)
            return "0%";
        if (pct < 0.1)
            return "<0.1%";
        if (pct >= 99.95)
            return "100%";
        return $"{pct:0.0}%";
    }
}

public sealed partial class AnalyzableDriveOption : ObservableObject
{
    public string Root { get; }
    public string Letter { get; }
    public string BareLetter { get; }
    public string VolumeLabel { get; }
    public DriveType DriveType { get; }
    public string DriveFormat { get; }
    public long TotalBytes { get; }
    public long FreeBytes { get; }
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedPercent => TotalBytes > 0 ? Math.Clamp(UsedBytes * 100.0 / TotalBytes, 0.0, 100.0) : 0.0;
    public bool IsSystemDrive { get; }
    public bool SupportsRelocation { get; }
    public bool? IsSsd { get; }

    public string IconGlyph => DriveType == DriveType.Removable ? "\uE88E" : "\uEDA2";
    public bool IsUsageHigh => UsedPercent is >= 80 and < 90;
    public bool IsUsageCritical => UsedPercent >= 90;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExternalWindowGlyph))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    public partial bool IsCurrentDrive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowExternalWindowGlyph))]
    [NotifyPropertyChangedFor(nameof(TooltipText))]
    public partial bool IsWindowOpen { get; set; }

    public bool ShowExternalWindowGlyph => !IsSystemDrive && !IsCurrentDrive;

    public string DriveKindLabel =>
        IsSystemDrive ? Localizer.Get("DiskTreeDriveSystemTag")
        : DriveType == DriveType.Removable ? Localizer.Get("DiskTreeDriveRemovableTag")
        : DriveType == DriveType.Ram ? Localizer.Get("DiskTreeDriveRamTag")
        : Localizer.Get("DiskTreeDriveFixedTag");

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(VolumeLabel))
                return $"{Letter} {VolumeLabel}";
            return $"{Letter} {DriveKindLabel}";
        }
    }

    public string CapacitySummary =>
        TotalBytes > 0
            ? $"{ByteSize.Format(UsedBytes)} / {ByteSize.Format(TotalBytes)}"
            : Letter;

    public string SubtitleText
    {
        get
        {
            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(VolumeLabel))
                parts.Add(VolumeLabel);
            parts.Add(DriveKindLabel);
            if (!string.IsNullOrWhiteSpace(DriveFormat))
                parts.Add(DriveFormat);
            return string.Join(" · ", parts);
        }
    }

    public string TooltipText
    {
        get
        {
            var summary = TotalBytes > 0
                ? string.Format(
                    Localizer.Get("DiskTreeDriveUsageSummary"),
                    BareLetter,
                    ByteSize.Format(UsedBytes),
                    ByteSize.Format(TotalBytes),
                    ByteSize.Format(FreeBytes))
                : Root;

            var actionHint = IsCurrentDrive
                ? string.Format(Localizer.Get("DiskTreeCurrentDriveTooltip"), BareLetter)
                : IsSystemDrive
                    ? string.Format(Localizer.Get("DiskTreeFocusDriveWindowTooltip"), BareLetter)
                    : IsWindowOpen
                        ? string.Format(Localizer.Get("DiskTreeFocusDriveWindowTooltip"), BareLetter)
                        : string.Format(Localizer.Get("DiskTreeOpenDriveWindowTooltip"), BareLetter);

            return $"{summary}\n{SubtitleText}\n{actionHint}";
        }
    }

    public AnalyzableDriveOption(
        string root,
        string volumeLabel,
        DriveType driveType,
        string driveFormat,
        long totalBytes,
        long freeBytes,
        bool isSystemDrive,
        bool? isSsd
    )
    {
        Root = root.EndsWith('\\') ? root : root + "\\";
        Letter = Root.TrimEnd('\\', '/');
        BareLetter = Letter.TrimEnd(':');
        VolumeLabel = volumeLabel.Trim();
        DriveType = driveType;
        DriveFormat = driveFormat.Trim();
        TotalBytes = Math.Max(0, totalBytes);
        FreeBytes = Math.Max(0, freeBytes);
        IsSystemDrive = isSystemDrive;
        SupportsRelocation = driveType == DriveType.Fixed
            && string.Equals(DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        IsSsd = isSsd;
    }

    public AnalyzableDriveOption CloneForWindow(string currentDriveRoot, IReadOnlySet<string> openWindowRoots) =>
        new(Root, VolumeLabel, DriveType, DriveFormat, TotalBytes, FreeBytes, IsSystemDrive, IsSsd)
        {
            IsCurrentDrive = string.Equals(Root, currentDriveRoot, StringComparison.OrdinalIgnoreCase),
            IsWindowOpen = !IsSystemDrive && openWindowRoots.Contains(Root),
        };
}

internal static class DiskTreeBreadcrumbsBuilder
{
    public static List<DiskTreeBreadcrumbItem> Build(string? fullPath, string fallbackRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return [];

        var root = Path.GetPathRoot(fullPath) ?? fallbackRoot;
        var crumbs = new List<DiskTreeBreadcrumbItem>();
        var trimmed = fullPath.TrimEnd('\\');
        var rootTrimmed = root.TrimEnd('\\');

        if (string.Equals(trimmed, rootTrimmed, StringComparison.OrdinalIgnoreCase))
        {
            crumbs.Add(new DiskTreeBreadcrumbItem(root, root, isLast: true));
            return crumbs;
        }

        var relative = fullPath.Length > root.Length
            ? fullPath[root.Length..].Trim('\\')
            : "";
        var parts = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        crumbs.Add(new DiskTreeBreadcrumbItem(root, root, isLast: parts.Length == 0));

        var acc = root;
        for (var i = 0; i < parts.Length; i++)
        {
            acc = acc.EndsWith('\\') ? acc + parts[i] : acc + "\\" + parts[i];
            crumbs.Add(new DiskTreeBreadcrumbItem(parts[i], acc, isLast: i == parts.Length - 1));
        }

        return crumbs;
    }
}

internal static class DiskTreeExplorerHelper
{
    private static readonly ILogger Log = LogManager.CreateLogger("DiskTreeExplorer");

    internal static string BuildExplorerArguments(string path, bool selectItem)
    {
        var normalized = path.Trim();
        var root = Path.GetPathRoot(normalized);
        var isRoot = !string.IsNullOrEmpty(root)
            && string.Equals(normalized.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        if (selectItem && !isRoot)
            return $"/select,\"{normalized.TrimEnd('\\')}\"";

        if (isRoot)
            return root!;

        return $"\"{normalized.TrimEnd('\\')}\"";
    }

    internal static void OpenPathInExplorer(string? path, bool selectItem)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = BuildExplorerArguments(path, selectItem),
                UseShellExecute = true,
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open Explorer for {path}");
        }
    }

    internal static async Task<bool> CopyTextPathAsync(string? path, Window? preferredOwner = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var owner = preferredOwner
                ?? (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            if (owner?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(path);
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to copy path {path}");
        }
        return false;
    }
}

public sealed class DiskTreeQuickJumpItem
{
    public string LabelKey { get; }
    public string Path { get; }
    public string IconGlyph { get; }

    public string DisplayName =>
        string.IsNullOrEmpty(LabelKey) ? Path : Localizer.Get(LabelKey);

    public DiskTreeQuickJumpItem(string labelKey, string path, string iconGlyph)
    {
        LabelKey = labelKey;
        Path = path;
        IconGlyph = iconGlyph;
    }
}

public sealed class DiskTreeBreadcrumbItem
{
    public string Label { get; }
    public string FullPath { get; }
    public bool IsLast { get; }

    public DiskTreeBreadcrumbItem(string label, string fullPath, bool isLast)
    {
        Label = label;
        FullPath = fullPath;
        IsLast = isLast;
    }
}

public sealed class DiskTreeRelocatedEntry
{
    public string SourcePath { get; }
    public string TargetPath { get; }
    public string DisplayName { get; }
    public string TargetDriveLetter { get; }
    public long LastKnownBytes { get; }
    public bool LinkExists { get; }
    public bool TargetExists { get; }
    public bool IsManaged { get; }

    public string SizeText => LastKnownBytes > 0 ? ByteSize.Format(LastKnownBytes) : "";
    public bool HasSizeText => LastKnownBytes > 0;
    public string RouteSummary => $"{SourcePath} → {TargetPath}";
    public string CompactTargetText =>
        LastKnownBytes > 0
            ? $"→ {TargetDriveLetter} · {ByteSize.Format(LastKnownBytes)}"
            : $"→ {TargetDriveLetter}";
    public bool CanRestore => LinkExists && TargetExists;

    internal DiskTreeRelocatedEntry(RelocatedDirectorySummary summary)
    {
        SourcePath = summary.SourcePath;
        TargetPath = summary.TargetPath;
        var leaf = Path.GetFileName(summary.SourcePath);
        DisplayName = string.IsNullOrEmpty(leaf) ? summary.SourcePath : leaf;
        var targetRoot = Path.GetPathRoot(summary.TargetPath);
        TargetDriveLetter = string.IsNullOrEmpty(targetRoot)
            ? summary.TargetPath
            : targetRoot.TrimEnd('\\');
        LastKnownBytes = summary.LastKnownBytes;
        LinkExists = summary.LinkExists;
        TargetExists = summary.TargetExists;
        IsManaged = summary.IsManaged;
    }
}

public sealed partial class DiskTreeRow : ObservableObject
{
    public string RowKey { get; }
    public DiskTreeRowKind Kind { get; }
    internal DiskTreeNode Node { get; }
    public string FullPath { get; }
    public string? ParentRowKey { get; }
    public int Depth { get; }
    public bool IsRoot { get; }
    public bool CanExpand { get; }

    public Thickness IndentMargin => new(Depth * 16, 0, 0, 0);

    public string DisplayName { get; }
    public string FullPathTooltip { get; }
    public string IconGlyph { get; }

    public bool IsDirectoryRow => Kind == DiskTreeRowKind.Directory;
    public bool IsBucketRow => Kind == DiskTreeRowKind.DirectFilesBucket;
    public bool IsFileRow => Kind == DiskTreeRowKind.File;
    public bool IsRelocatedJunction { get; }
    public bool IsProtected { get; }
    public bool IsAccessDenied { get; }
    public bool IsCloudPlaceholder { get; }
    public bool IsReparsePoint { get; }
    public string? ReparseTarget { get; }
    public long? RelocatedKnownBytes { get; }

    public long SizeBytes { get; }
    public string SizeText { get; }
    public bool IsLargeSize => SizeBytes >= DiskSpaceItem.LargeSizeThresholdBytes;
    public bool IsZeroSize => SizeBytes == 0;
    public string RelocatedSizeSubText { get; }
    public bool HasRelocatedSizeSubText => RelocatedSizeSubText.Length > 0;

    public double ShareOfParent { get; }
    public double ShareOfVolume { get; }
    public double ShareOfParentPercent => Math.Clamp(ShareOfParent * 100.0, 0.0, 100.0);
    public bool IsZeroShare => ShareOfParent <= 0;
    public bool IsHighShare => !IsRoot && SizeBytes > 0 && ShareOfParent >= 0.35;
    public bool IsEmphasizedShare => IsLargeSize || IsHighShare;
    public bool IsCriticalShare => !IsRoot && IsLargeSize && ShareOfParent >= 0.30;
    public string SharePercentText { get; }
    public string ShareTooltipText { get; }

    public int FileCount { get; }
    public int DirCount { get; }
    public string ItemCountText { get; }
    public string ItemCountTooltip { get; }

    public DiskPathTier GuardTier { get; }
    public string GuardReasonCode { get; }
    public RelocationRouteKind RouteKind { get; }
    public string? DedicatedItemNameKey { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronGlyph))]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingChildren { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueuedOrRunning))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HasStatusBadge))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    [NotifyPropertyChangedFor(nameof(StatusIsSuccess))]
    [NotifyPropertyChangedFor(nameof(StatusIsWarning))]
    [NotifyPropertyChangedFor(nameof(StatusIsAccent))]
    [NotifyPropertyChangedFor(nameof(StatusIsNeutral))]
    [NotifyPropertyChangedFor(nameof(CanRelocate))]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    [NotifyPropertyChangedFor(nameof(CanPrimaryAction))]
    [NotifyPropertyChangedFor(nameof(CanRetarget))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    public partial bool IsRunningInQueue { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueuedOrRunning))]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(HasStatusBadge))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    [NotifyPropertyChangedFor(nameof(StatusIsSuccess))]
    [NotifyPropertyChangedFor(nameof(StatusIsWarning))]
    [NotifyPropertyChangedFor(nameof(StatusIsAccent))]
    [NotifyPropertyChangedFor(nameof(StatusIsNeutral))]
    [NotifyPropertyChangedFor(nameof(CanRelocate))]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    [NotifyPropertyChangedFor(nameof(CanPrimaryAction))]
    [NotifyPropertyChangedFor(nameof(CanRetarget))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    public partial bool IsQueuedInQueue { get; set; }

    public bool IsQueuedOrRunning => IsRunningInQueue || IsQueuedInQueue;
    public string ChevronGlyph => IsExpanded ? "\uE70D" : "\uE76C";

    // Status pill priority: Running/Queued > Relocated > Protected > AccessDenied > UserFolder > Dedicated
    private readonly string _baseStatusText;
    private readonly string _baseStatusTooltip;
    private readonly int _baseStatusKind; // 0=none, 1=success, 2=warning, 3=accent, 4=neutral

    public string StatusText =>
        IsRunningInQueue ? Localizer.Get("DiskTreeStatusRunning")
        : IsQueuedInQueue ? Localizer.Get("DiskTreeStatusQueued")
        : _baseStatusText;

    public bool HasStatusBadge => StatusText.Length > 0;

    public string StatusTooltip =>
        IsRunningInQueue ? Localizer.Get("DiskTreeStatusRunningTooltip")
        : IsQueuedInQueue ? Localizer.Get("DiskTreeStatusQueuedTooltip")
        : _baseStatusTooltip;

    public bool StatusIsSuccess => !IsQueuedOrRunning && _baseStatusKind == 1;
    public bool StatusIsWarning => !IsQueuedOrRunning && _baseStatusKind == 2;
    public bool StatusIsAccent => IsQueuedOrRunning || _baseStatusKind == 3;
    public bool StatusIsNeutral => !IsQueuedOrRunning && _baseStatusKind == 4;

    private readonly bool _baseCanRelocate;
    private readonly bool _baseCanRestore;
    private readonly bool _baseCanRetarget;
    private readonly bool _baseCanDelete;

    public bool ShowRelocateButton => IsDirectoryRow && !IsRoot && !IsRelocatedJunction;
    public bool ShowRestoreButton => IsDirectoryRow && !IsRoot && IsRelocatedJunction;
    public bool ShowPrimaryActionButton => IsDirectoryRow && !IsRoot;
    public bool ShowRetargetButton => IsDirectoryRow && !IsRoot && IsRelocatedJunction;
    public bool ShowDeleteButton => !IsBucketRow && !IsRoot;
    public bool ShowMoreButton => !IsBucketRow;
    public bool CanRescanSubtree => IsDirectoryRow;
    public bool CanJumpToParent => !IsRoot && (!string.IsNullOrEmpty(ParentRowKey) || Node.Parent is not null);
    public bool HasDedicatedMigrator =>
        IsDirectoryRow
        && !IsRoot
        && !string.IsNullOrWhiteSpace(DedicatedItemNameKey)
        && RouteKind is RelocationRouteKind.UserFolderShellRedirect
            or RelocationRouteKind.DedicatedWsl
            or RelocationRouteKind.DedicatedDocker
            or RelocationRouteKind.DedicatedDeveloperCache;
    public bool HasRelocatedTarget => IsRelocatedJunction && !string.IsNullOrWhiteSpace(ReparseTarget);

    public bool CanRelocate => _baseCanRelocate && !IsQueuedOrRunning;
    public bool CanRestore => _baseCanRestore && !IsQueuedOrRunning;
    public bool CanPrimaryAction => IsRelocatedJunction ? CanRestore : CanRelocate;
    public bool CanRetarget => _baseCanRetarget && !IsQueuedOrRunning;
    public bool CanDelete => _baseCanDelete && !IsQueuedOrRunning;

    public string RelocateTooltip { get; }
    public string RestoreTooltip { get; }
    public string PrimaryActionTooltip => IsRelocatedJunction ? RestoreTooltip : RelocateTooltip;
    public string RetargetTooltip { get; }
    public string DeleteTooltip { get; }

    private readonly string _relocateButtonText;
    private readonly string _restoreButtonText;
    public string PrimaryActionText => IsRelocatedJunction ? _restoreButtonText : _relocateButtonText;
    public string RetargetButtonText { get; }
    public string DeleteButtonText { get; }
    public string MoreButtonTooltip { get; }

    internal DiskTreeRow(
        string rowKey,
        DiskTreeRowKind kind,
        DiskTreeNode node,
        string? parentRowKey,
        int depth,
        bool isExpanded,
        long rootTotalBytes,
        DiskPathGuardResult? guard,
        RelocationRouteInfo? route,
        long? relocatedKnownBytes,
        bool hasTargetDrive,
        bool hasAlternativeTargetDrive,
        bool isRunning,
        bool isQueued,
        bool? canExpandOverride = null,
        bool supportsRelocation = true,
        string? driveLetter = null
    )
    {
        RowKey = rowKey;
        Kind = kind;
        Node = node;
        FullPath = node.FullPath;
        ParentRowKey = parentRowKey;
        Depth = depth;
        IsExpanded = isExpanded;
        IsRoot = kind == DiskTreeRowKind.Directory && depth == 0 && node.Parent is null;
        IsRunningInQueue = isRunning;
        IsQueuedInQueue = isQueued;
        RelocatedKnownBytes = relocatedKnownBytes;

        _relocateButtonText = Localizer.Get("DiskTreeActionRelocate");
        _restoreButtonText = Localizer.Get("DiskTreeActionRestore");
        RetargetButtonText = Localizer.Get("DiskTreeActionRetarget");
        DeleteButtonText = Localizer.Get("DiskTreeActionDelete");
        MoreButtonTooltip = Localizer.Get("DiskTreeActionMore");

        if (kind == DiskTreeRowKind.DirectFilesBucket)
        {
            SizeBytes = node.DirectFileBytes;
            FileCount = node.DirectFileCount;
            DirCount = 0;
            CanExpand = node.DirectFileCount > 0;
            DisplayName = string.Format(Localizer.Get("DiskTreeDirectFilesBucket"), node.DirectFileCount);
            FullPathTooltip = string.Format(Localizer.Get("DiskTreeDirectFilesTooltip"), node.FullPath, node.DirectFileCount);
            IconGlyph = "\uE8A5";
            ShareOfParent = node.SizeBytes > 0 ? Math.Clamp((double)SizeBytes / node.SizeBytes, 0d, 1d) : 0d;
            ShareOfVolume = rootTotalBytes > 0 ? Math.Clamp((double)SizeBytes / rootTotalBytes, 0d, 1d) : 0d;
            SizeText = ByteSize.Format(SizeBytes);
            RelocatedSizeSubText = "";
            ItemCountText = FileCount.ToString("N0");
            ItemCountTooltip = string.Format(Localizer.Get("DiskTreeItemCountFilesOnly"), FileCount);
            GuardTier = DiskPathTier.Tier2Standard;
            GuardReasonCode = "Standard";
            RouteKind = RelocationRouteKind.DirectoryJunction;
            _baseStatusText = "";
            _baseStatusTooltip = "";
            _baseStatusKind = 0;
            RelocateTooltip = "";
            RestoreTooltip = "";
            RetargetTooltip = "";
            DeleteTooltip = "";
        }
        else
        {
            SizeBytes = node.SizeBytes;
            FileCount = node.IsDirectory ? node.SubtreeFileCount : 1;
            DirCount = node.IsDirectory ? node.SubtreeDirCount : 0;
            IsReparsePoint = node.IsReparsePoint;
            ReparseTarget = node.ReparseTarget;
            IsRelocatedJunction = node.IsRelocatedJunction;
            IsAccessDenied = node.IsAccessDenied;
            IsCloudPlaceholder = node.IsCloudPlaceholder;

            CanExpand = canExpandOverride
                ?? (kind == DiskTreeRowKind.Directory
                    && !node.IsReparsePoint
                    && (node.SubtreeDirCount > 0 || node.DirectFileCount > 0));

            DisplayName = node.Name;
            FullPathTooltip = IsRelocatedJunction && !string.IsNullOrWhiteSpace(ReparseTarget)
                ? $"{node.FullPath}\n→ {ReparseTarget}"
                : node.FullPath;

            GuardTier = guard?.Tier ?? DiskPathTier.Tier2Standard;
            GuardReasonCode = guard?.ReasonCode ?? "Standard";
            IsProtected = GuardTier == DiskPathTier.Tier0Blocked;
            RouteKind = route?.Route ?? RelocationRouteKind.DirectoryJunction;
            DedicatedItemNameKey = route?.DedicatedItemNameKey;

            IconGlyph = IsRoot ? "\uEDA2"
                : IsFileRow ? "\uE7C3"
                : IsRelocatedJunction ? "\uE71B"
                : IsReparsePoint ? "\uE71B"
                : IsCloudPlaceholder ? "\uE753"
                : IsProtected ? "\uE72E"
                : RouteKind == RelocationRouteKind.UserFolderShellRedirect ? "\uE77B"
                : "\uE8B7";

            ShareOfParent = IsRoot ? 1.0
                : node.Parent is { SizeBytes: > 0 } ? Math.Clamp((double)SizeBytes / node.Parent.SizeBytes, 0d, 1d)
                : 0d;
            ShareOfVolume = rootTotalBytes > 0 ? Math.Clamp((double)SizeBytes / rootTotalBytes, 0d, 1d) : 0d;

            SizeText = ByteSize.Format(SizeBytes);
            if (IsRelocatedJunction && !string.IsNullOrWhiteSpace(ReparseTarget))
            {
                var targetDrive = Path.GetPathRoot(ReparseTarget)?.TrimEnd('\\') ?? "";
                RelocatedSizeSubText = relocatedKnownBytes is > 0
                    ? $"→ {targetDrive} {ByteSize.Format(relocatedKnownBytes.Value)}"
                    : $"→ {targetDrive}";
            }
            else
            {
                RelocatedSizeSubText = "";
            }

            if (IsFileRow)
            {
                ItemCountText = "";
                ItemCountTooltip = "";
            }
            else if (IsRelocatedJunction)
            {
                ItemCountText = "—";
                ItemCountTooltip = !string.IsNullOrWhiteSpace(ReparseTarget)
                    ? string.Format(Localizer.Get("DiskTreeRelocatedTooltip"), ReparseTarget)
                    : "";
            }
            else
            {
                var totalItems = FileCount + DirCount;
                ItemCountText = totalItems > 0 ? totalItems.ToString("N0") : "0";
                ItemCountTooltip = string.Format(Localizer.Get("DiskTreeItemCountTooltip"), FileCount, DirCount);
            }

            // Status pill (single concise badge)
            if (IsRelocatedJunction)
            {
                _baseStatusText = Localizer.Get("DiskTreeStatusRelocated");
                _baseStatusTooltip = !string.IsNullOrWhiteSpace(ReparseTarget)
                    ? string.Format(Localizer.Get("DiskTreeRelocatedTooltip"), ReparseTarget)
                    : _baseStatusText;
                _baseStatusKind = 1;
            }
            else if (IsProtected && !IsRoot)
            {
                _baseStatusText = Localizer.Get("DiskTreeStatusProtected");
                _baseStatusTooltip = DiskTreeLocalizationHelper.LocalizeGuardReason(GuardReasonCode, guard?.Reasons.FirstOrDefault());
                _baseStatusKind = 4;
            }
            else if (IsAccessDenied)
            {
                _baseStatusText = Localizer.Get("DiskTreeStatusAccessDenied");
                _baseStatusTooltip = Localizer.Get("DiskTreeStatusAccessDeniedTooltip");
                _baseStatusKind = 2;
            }
            else if (RouteKind == RelocationRouteKind.UserFolderShellRedirect)
            {
                _baseStatusText = Localizer.Get("DiskTreeStatusUserFolder");
                _baseStatusTooltip = Localizer.Get("DiskTreeStatusUserFolderTooltip");
                _baseStatusKind = 3;
            }
            else if (RouteKind is RelocationRouteKind.DedicatedWsl or RelocationRouteKind.DedicatedDocker or RelocationRouteKind.DedicatedDeveloperCache)
            {
                _baseStatusText = Localizer.Get("DiskTreeStatusDedicated");
                _baseStatusTooltip = string.Format(
                    Localizer.Get("DiskTreeStatusDedicatedTooltip"),
                    route is not null ? DiskTreeLocalizationHelper.LocalizeDedicatedItemName(route) : "");
                _baseStatusKind = 3;
            }
            else
            {
                _baseStatusText = "";
                _baseStatusTooltip = "";
                _baseStatusKind = 0;
            }

            // Action availability & tooltips
            if (IsDirectoryRow && !IsRoot)
            {
                if (IsProtected)
                {
                    var reason = DiskTreeLocalizationHelper.LocalizeGuardReason(GuardReasonCode, guard?.Reasons.FirstOrDefault());
                    _baseCanRelocate = false;
                    _baseCanRestore = false;
                    _baseCanRetarget = false;
                    _baseCanDelete = false;
                    RelocateTooltip = reason;
                    RestoreTooltip = reason;
                    RetargetTooltip = reason;
                    DeleteTooltip = reason;
                }
                else if (IsRelocatedJunction)
                {
                    _baseCanRelocate = false;
                    _baseCanRestore = !string.IsNullOrWhiteSpace(ReparseTarget);
                    _baseCanRetarget = hasAlternativeTargetDrive && !string.IsNullOrWhiteSpace(ReparseTarget);
                    _baseCanDelete = true;
                    RelocateTooltip = "";
                    RestoreTooltip = !string.IsNullOrWhiteSpace(driveLetter)
                        && !string.Equals(driveLetter, DiskSpaceItemManager.SystemDriveLetter, StringComparison.OrdinalIgnoreCase)
                        ? string.Format(Localizer.Get("DiskTreeActionRestoreToDriveTooltip"), driveLetter)
                        : Localizer.Get("DiskTreeActionRestoreTooltip");
                    RetargetTooltip = _baseCanRetarget
                        ? Localizer.Get("DiskTreeActionRetargetTooltip")
                        : Localizer.Get("DiskTreeActionNoOtherDriveTooltip");
                    DeleteTooltip = Localizer.Get("DiskTreeActionDeleteJunctionTooltip");
                }
                else if (IsReparsePoint)
                {
                    _baseCanRelocate = false;
                    _baseCanRestore = false;
                    _baseCanRetarget = false;
                    _baseCanDelete = true;
                    RelocateTooltip = Localizer.Get("DiskTreeActionReparseNoMoveTooltip");
                    RestoreTooltip = "";
                    RetargetTooltip = "";
                    DeleteTooltip = Localizer.Get("DiskTreeActionDeletePermanentTooltip");
                }
                else
                {
                    _baseCanRelocate = (supportsRelocation && hasTargetDrive) || RouteKind == RelocationRouteKind.DedicatedWsl;
                    _baseCanRestore = false;
                    _baseCanRetarget = false;
                    _baseCanDelete = true;
                    RelocateTooltip = RouteKind == RelocationRouteKind.DedicatedWsl
                        ? Localizer.Get("DiskTreeActionWslGuideTooltip")
                        : !supportsRelocation
                            ? Localizer.Get("DiskTreeActionRelocateNonNtfsTooltip")
                            : hasTargetDrive
                                ? Localizer.Get("DiskTreeActionRelocateTooltip")
                                : Localizer.Get("DiskTreeActionNoTargetDriveTooltip");
                    RestoreTooltip = "";
                    RetargetTooltip = "";
                    DeleteTooltip = Localizer.Get("DiskTreeActionDeletePermanentTooltip");
                }
            }
            else if (IsFileRow)
            {
                _baseCanRelocate = false;
                _baseCanRestore = false;
                _baseCanRetarget = false;
                _baseCanDelete = !IsProtected;
                RelocateTooltip = "";
                RestoreTooltip = "";
                RetargetTooltip = "";
                DeleteTooltip = IsProtected
                    ? DiskTreeLocalizationHelper.LocalizeGuardReason(GuardReasonCode, guard?.Reasons.FirstOrDefault())
                    : Localizer.Get("DiskTreeActionDeletePermanentTooltip");
            }
            else
            {
                RelocateTooltip = "";
                RestoreTooltip = "";
                RetargetTooltip = "";
                DeleteTooltip = "";
            }
        }

        SharePercentText = DiskTreeLocalizationHelper.FormatSharePercent(ShareOfParent);
        ShareTooltipText = !string.IsNullOrWhiteSpace(driveLetter)
            && !string.Equals(driveLetter, DiskSpaceItemManager.SystemDriveLetter, StringComparison.OrdinalIgnoreCase)
            ? string.Format(
                Localizer.Get("DiskTreeShareTooltipDrive"),
                DiskTreeLocalizationHelper.FormatSharePercent(ShareOfParent),
                DiskTreeLocalizationHelper.FormatSharePercent(ShareOfVolume),
                driveLetter
            )
            : string.Format(
                Localizer.Get("DiskTreeShareTooltip"),
                DiskTreeLocalizationHelper.FormatSharePercent(ShareOfParent),
                DiskTreeLocalizationHelper.FormatSharePercent(ShareOfVolume)
            );
    }

    public static string BucketKeyFor(string directoryPath) => directoryPath + "|<files>";
}

/// <summary>
///     Flattens the hierarchical <see cref="DiskTreeIndexService" /> into a single
///     <see cref="FastObservableCollection{T}" /> for Avalonia <c>ItemsControl</c> +
///     <c>VirtualizingStackPanel</c>, supporting lazy directory/file expansion, size filtering,
///     and search subtrees without third-party TreeDataGrid dependencies.
/// </summary>
internal readonly record struct DiskTreeExpansionSnapshot(
    HashSet<string> ExpandedDirs,
    HashSet<string> ExpandedBuckets
);

internal sealed class DiskTreeFlattener
{
    public const long SmallItemThresholdBytes = 10L * 1024 * 1024;

    private readonly HashSet<string> _expandedDirs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedBuckets = new(StringComparer.OrdinalIgnoreCase);

    public FastObservableCollection<DiskTreeRow> Rows { get; } = [];

    public DiskTreeExpansionSnapshot CaptureExpansionSnapshot() =>
        new(
            new HashSet<string>(_expandedDirs, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(_expandedBuckets, StringComparer.OrdinalIgnoreCase)
        );

    public void ApplyRows(List<DiskTreeRow> rows)
    {
        if (rows.Count == 0)
        {
            if (Rows.Count > 0)
                Rows.Clear();
            return;
        }
        Rows.Replace(rows);
    }

    public bool IsDirExpanded(string path) => _expandedDirs.Contains(path);
    public bool IsBucketExpanded(string dirPath) => _expandedBuckets.Contains(dirPath);

    public void ResetExpansion(string? rootPath)
    {
        _expandedDirs.Clear();
        _expandedBuckets.Clear();
        if (!string.IsNullOrWhiteSpace(rootPath))
            _expandedDirs.Add(rootPath);
    }

    public void SetDirExpanded(string path, bool expanded)
    {
        if (expanded)
            _expandedDirs.Add(path);
        else
            _expandedDirs.Remove(path);
    }

    public void SetBucketExpanded(string dirPath, bool expanded)
    {
        if (expanded)
            _expandedBuckets.Add(dirPath);
        else
            _expandedBuckets.Remove(dirPath);
    }

    public void ExpandAncestorChain(DiskTreeNode node, bool expandSelf = false)
    {
        var cur = expandSelf ? node : node.Parent;
        while (cur is not null)
        {
            if (cur.IsDirectory && !cur.IsReparsePoint)
                _expandedDirs.Add(cur.FullPath);
            cur = cur.Parent;
        }
    }

    public void CollapseAll(string? keepRootPath)
    {
        _expandedDirs.Clear();
        _expandedBuckets.Clear();
        if (!string.IsNullOrWhiteSpace(keepRootPath))
            _expandedDirs.Add(keepRootPath);
    }

    public void Rebuild(
        DiskTreeIndexService index,
        DiskSpaceOperationQueue queue,
        DiskPathGuardContext guardCtx,
        RelocationPathMapperContext mapperCtx,
        bool hideSmallItems,
        string[]? searchTerms,
        string? selectedRowKey,
        IReadOnlyDictionary<string, long> relocatedBytesBySource,
        IReadOnlyList<DriveOption> targetDrives,
        bool supportsRelocation = true,
        string? driveLetter = null
    )
    {
        var result = BuildRows(
            new DiskTreeExpansionSnapshot(_expandedDirs, _expandedBuckets),
            index,
            queue.SnapshotTreeOperations(),
            guardCtx,
            mapperCtx,
            hideSmallItems,
            searchTerms,
            selectedRowKey,
            relocatedBytesBySource,
            targetDrives,
            supportsRelocation,
            driveLetter
        );
        ApplyRows(result);
    }

    public static List<DiskTreeRow> BuildRows(
        DiskTreeExpansionSnapshot expansion,
        DiskTreeIndexService index,
        DiskSpaceOperationQueue.TreeQueueSnapshot queue,
        DiskPathGuardContext guardCtx,
        RelocationPathMapperContext mapperCtx,
        bool hideSmallItems,
        string[]? searchTerms,
        string? selectedRowKey,
        IReadOnlyDictionary<string, long> relocatedBytesBySource,
        IReadOnlyList<DriveOption> targetDrives,
        bool supportsRelocation = true,
        string? driveLetter = null
    )
    {
        var root = index.Root;
        if (root is null)
            return [];

        var rootTotal = root.SizeBytes;
        var hasTargetDrive = targetDrives.Count > 0;
        var result = new List<DiskTreeRow>(64);

        if (searchTerms is { Length: > 0 })
        {
            var matchedDirs = index.SearchDirectories(searchTerms, maxResults: 150);
            if (matchedDirs.Count == 0)
                return [];

            var allowed = new HashSet<DiskTreeNode>(ReferenceEqualityComparer.Instance);
            foreach (var match in matchedDirs)
            {
                var cur = match;
                while (cur is not null)
                {
                    if (!allowed.Add(cur))
                        break;
                    cur = cur.Parent;
                }
            }

            EmitSearchSubtree(
                root,
                parentRowKey: null,
                depth: 0,
                allowed,
                index,
                queue,
                guardCtx,
                mapperCtx,
                rootTotal,
                selectedRowKey,
                relocatedBytesBySource,
                targetDrives,
                hasTargetDrive,
                supportsRelocation,
                driveLetter,
                result
            );
            return result;
        }

        var selectedAncestorPaths = CollectSelectedAncestors(index, selectedRowKey);

        EmitNormalSubtree(
            expansion,
            root,
            parentRowKey: null,
            depth: 0,
            index,
            queue,
            guardCtx,
            mapperCtx,
            hideSmallItems,
            rootTotal,
            selectedRowKey,
            selectedAncestorPaths,
            relocatedBytesBySource,
            targetDrives,
            hasTargetDrive,
            supportsRelocation,
            driveLetter,
            result
        );

        return result;
    }

    private static HashSet<string> CollectSelectedAncestors(DiskTreeIndexService index, string? selectedRowKey)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(selectedRowKey))
            return set;

        var path = selectedRowKey.EndsWith("|<files>", StringComparison.Ordinal)
            ? selectedRowKey[..^8]
            : selectedRowKey;
        var node = index.FindNode(path);
        var cur = node;
        while (cur is not null)
        {
            set.Add(cur.FullPath);
            cur = cur.Parent;
        }
        return set;
    }

    private static void EmitNormalSubtree(
        DiskTreeExpansionSnapshot expansion,
        DiskTreeNode node,
        string? parentRowKey,
        int depth,
        DiskTreeIndexService index,
        DiskSpaceOperationQueue.TreeQueueSnapshot queue,
        DiskPathGuardContext guardCtx,
        RelocationPathMapperContext mapperCtx,
        bool hideSmallItems,
        long rootTotal,
        string? selectedRowKey,
        HashSet<string> selectedAncestors,
        IReadOnlyDictionary<string, long> relocatedBytesBySource,
        IReadOnlyList<DriveOption> targetDrives,
        bool hasTargetDrive,
        bool supportsRelocation,
        string? driveLetter,
        List<DiskTreeRow> output
    )
    {
        var isExpanded = expansion.ExpandedDirs.Contains(node.FullPath) && !node.IsReparsePoint;
        var row = CreateDirectoryRow(
            node,
            index,
            parentRowKey,
            depth,
            isExpanded,
            rootTotal,
            queue,
            guardCtx,
            mapperCtx,
            selectedRowKey,
            relocatedBytesBySource,
            targetDrives,
            hasTargetDrive,
            supportsRelocation,
            driveLetter
        );
        output.Add(row);

        if (!isExpanded)
            return;

        // Materialize directory children from MFT/index on demand (pure in-memory for MFT).
        var subDirs = index.GetChildren(node.FullPath, includeDirectFiles: false);
        var includeBucket = node.DirectFileCount > 0
            && (!hideSmallItems
                || node.DirectFileBytes >= SmallItemThresholdBytes
                || expansion.ExpandedBuckets.Contains(node.FullPath));

        var bucketEmitted = false;
        void TryEmitBucketBefore(long nextChildBytes)
        {
            if (!includeBucket || bucketEmitted || node.DirectFileBytes < nextChildBytes)
                return;
            bucketEmitted = true;
            EmitDirectFilesBucket(
                expansion,
                node,
                index,
                row.RowKey,
                depth + 1,
                rootTotal,
                queue,
                guardCtx,
                hideSmallItems,
                selectedRowKey,
                driveLetter,
                output
            );
        }

        foreach (var child in subDirs)
        {
            if (!child.IsDirectory)
                continue;

            TryEmitBucketBefore(child.SizeBytes);

            if (hideSmallItems
                && child.SizeBytes < SmallItemThresholdBytes
                && !child.IsRelocatedJunction
                && !expansion.ExpandedDirs.Contains(child.FullPath)
                && !selectedAncestors.Contains(child.FullPath))
            {
                continue;
            }

            EmitNormalSubtree(
                expansion,
                child,
                row.RowKey,
                depth + 1,
                index,
                queue,
                guardCtx,
                mapperCtx,
                hideSmallItems,
                rootTotal,
                selectedRowKey,
                selectedAncestors,
                relocatedBytesBySource,
                targetDrives,
                hasTargetDrive,
                supportsRelocation,
                driveLetter,
                output
            );
        }

        if (includeBucket && !bucketEmitted)
        {
            EmitDirectFilesBucket(
                expansion,
                node,
                index,
                row.RowKey,
                depth + 1,
                rootTotal,
                queue,
                guardCtx,
                hideSmallItems,
                selectedRowKey,
                driveLetter,
                output
            );
        }
    }

    private static void EmitSearchSubtree(
        DiskTreeNode node,
        string? parentRowKey,
        int depth,
        HashSet<DiskTreeNode> allowed,
        DiskTreeIndexService index,
        DiskSpaceOperationQueue.TreeQueueSnapshot queue,
        DiskPathGuardContext guardCtx,
        RelocationPathMapperContext mapperCtx,
        long rootTotal,
        string? selectedRowKey,
        IReadOnlyDictionary<string, long> relocatedBytesBySource,
        IReadOnlyList<DriveOption> targetDrives,
        bool hasTargetDrive,
        bool supportsRelocation,
        string? driveLetter,
        List<DiskTreeRow> output
    )
    {
        var matchingChildren = index.GetChildrenSnapshot(node).Where(allowed.Contains).ToList();
        foreach (var child in matchingChildren)
            index.EnsureReparseTargetResolved(child);
        var isExpanded = matchingChildren.Count > 0;
        var row = CreateDirectoryRow(
            node,
            index,
            parentRowKey,
            depth,
            isExpanded,
            rootTotal,
            queue,
            guardCtx,
            mapperCtx,
            selectedRowKey,
            relocatedBytesBySource,
            targetDrives,
            hasTargetDrive,
            supportsRelocation,
            driveLetter
        );
        output.Add(row);

        if (!isExpanded)
            return;

        foreach (var child in matchingChildren)
        {
            EmitSearchSubtree(
                child,
                row.RowKey,
                depth + 1,
                allowed,
                index,
                queue,
                guardCtx,
                mapperCtx,
                rootTotal,
                selectedRowKey,
                relocatedBytesBySource,
                targetDrives,
                hasTargetDrive,
                supportsRelocation,
                driveLetter,
                output
            );
        }
    }

    private static void EmitDirectFilesBucket(
        DiskTreeExpansionSnapshot expansion,
        DiskTreeNode dirNode,
        DiskTreeIndexService index,
        string parentRowKey,
        int depth,
        long rootTotal,
        DiskSpaceOperationQueue.TreeQueueSnapshot queue,
        DiskPathGuardContext guardCtx,
        bool hideSmallItems,
        string? selectedRowKey,
        string? driveLetter,
        List<DiskTreeRow> output
    )
    {
        var bucketKey = DiskTreeRow.BucketKeyFor(dirNode.FullPath);
        var isExpanded = expansion.ExpandedBuckets.Contains(dirNode.FullPath);
        var bucketRow = new DiskTreeRow(
            bucketKey,
            DiskTreeRowKind.DirectFilesBucket,
            dirNode,
            parentRowKey,
            depth,
            isExpanded,
            rootTotal,
            guard: null,
            route: null,
            relocatedKnownBytes: null,
            hasTargetDrive: false,
            hasAlternativeTargetDrive: false,
            isRunning: false,
            isQueued: false,
            driveLetter: driveLetter
        )
        {
            IsSelected = string.Equals(selectedRowKey, bucketKey, StringComparison.OrdinalIgnoreCase),
        };
        output.Add(bucketRow);

        if (!isExpanded)
            return;

        var filesSnapshot = index.GetDirectFilesSnapshot(dirNode);
        if (filesSnapshot is null)
            return;

        foreach (var file in filesSnapshot)
        {
            if (hideSmallItems
                && file.SizeBytes < SmallItemThresholdBytes
                && !string.Equals(selectedRowKey, file.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var guard = DiskPathGuard.Evaluate(file.FullPath, DiskPathAction.Delete, includeRuntimeChecks: false, guardCtx);
            var (isRunning, isQueued) = queue.GetState(file.FullPath);
            var fileRow = new DiskTreeRow(
                file.FullPath,
                DiskTreeRowKind.File,
                file,
                bucketKey,
                depth + 1,
                isExpanded: false,
                rootTotal,
                guard,
                route: null,
                relocatedKnownBytes: null,
                hasTargetDrive: false,
                hasAlternativeTargetDrive: false,
                isRunning,
                isQueued,
                driveLetter: driveLetter
            )
            {
                IsSelected = string.Equals(selectedRowKey, file.FullPath, StringComparison.OrdinalIgnoreCase),
            };
            output.Add(fileRow);
        }
    }

    private static DiskTreeRow CreateDirectoryRow(
        DiskTreeNode node,
        DiskTreeIndexService index,
        string? parentRowKey,
        int depth,
        bool isExpanded,
        long rootTotal,
        DiskSpaceOperationQueue.TreeQueueSnapshot queue,
        DiskPathGuardContext guardCtx,
        RelocationPathMapperContext mapperCtx,
        string? selectedRowKey,
        IReadOnlyDictionary<string, long> relocatedBytesBySource,
        IReadOnlyList<DriveOption> targetDrives,
        bool hasTargetDrive,
        bool supportsRelocation,
        string? driveLetter
    )
    {
        var guard = DiskPathGuard.Evaluate(node.FullPath, DiskPathAction.Relocate, includeRuntimeChecks: false, guardCtx);
        var route = guard.IsBlocked
            ? null
            : RelocationPathMapper.Resolve(node.FullPath, null, mapperCtx);

        relocatedBytesBySource.TryGetValue(node.FullPath, out var knownBytes);
        var hasAltDrive = node.IsRelocatedJunction && !string.IsNullOrWhiteSpace(node.ReparseTarget)
            && targetDrives.Any(d => !d.IsSameDrive(node.ReparseTarget));
        var (isRunning, isQueued) = queue.GetState(node.FullPath);
        var canExpand = index.CanNodeExpand(node);

        return new DiskTreeRow(
            node.FullPath,
            DiskTreeRowKind.Directory,
            node,
            parentRowKey,
            depth,
            isExpanded,
            rootTotal,
            guard,
            route,
            knownBytes > 0 ? knownBytes : null,
            hasTargetDrive,
            hasAltDrive,
            isRunning,
            isQueued,
            canExpandOverride: canExpand,
            supportsRelocation: supportsRelocation,
            driveLetter: driveLetter
        )
        {
            IsSelected = string.Equals(selectedRowKey, node.FullPath, StringComparison.OrdinalIgnoreCase),
        };
    }
}
