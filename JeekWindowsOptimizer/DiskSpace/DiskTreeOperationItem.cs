using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

/// <summary>
///     Queue item adapter for directory tree operations (relocate, restore, permanent delete)
///     so they execute serially through <see cref="DiskSpaceOperationQueue" /> with shared
///     progress reporting, pause/cancel plumbing, and ancestor/descendant path exclusion.
/// </summary>
internal sealed partial class DiskTreeOperationItem : DiskSpaceItem
{
    public override string GroupNameKey => "DiskSpaceTreeOperation";
    public override string NameKey { get; }
    public override string DescriptionKey => Action switch
    {
        DiskPathAction.Relocate => "DiskTreeActionRelocate",
        DiskPathAction.Restore => "DiskTreeActionRestore",
        DiskPathAction.DeleteLinkOnly => "DiskTreeConfirmRemoveLinkOnly",
        DiskPathAction.DeleteLinkAndTarget => "DiskTreeDeleteLinkAndTargetTitle",
        DiskPathAction.Delete => "DiskTreeActionDelete",
        _ => "DiskSpaceTreeMode",
    };
    public override string Name => $"{Description} {_leaf}";
    private readonly string _leaf;

    public DiskPathAction Action { get; }
    public string SourcePath { get; }
    public string? TargetPath { get; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasDeterminateProgress { get; set; }

    [ObservableProperty]
    public partial double ProgressPercent { get; set; }

    public bool WasCancelled { get; internal set; }

    public DiskTreeOperationItem(DiskPathAction action, string sourcePath, string? targetPath = null)
    {
        Action = action;
        SourcePath = DirectoryJunction.NormalizeDisplayPath(sourcePath);
        TargetPath = string.IsNullOrWhiteSpace(targetPath) ? null : DirectoryJunction.NormalizeDisplayPath(targetPath);
        NameKey = $"TreeOp:{action}:{SourcePath}";
        _leaf = Path.GetFileName(SourcePath);
        if (string.IsNullOrEmpty(_leaf))
            _leaf = SourcePath;
        State = DiskSpaceItemState.Scanned;
    }

    internal void MarkWorking()
    {
        ErrorMessage = null;
        WasCancelled = false;
        ProgressText = "";
        HasDeterminateProgress = false;
        ProgressPercent = 0;
        State = DiskSpaceItemState.Working;
    }

    internal void ReportProgress(string text, double? percent)
    {
        ProgressText = text;
        if (percent is { } pct)
        {
            ProgressPercent = Math.Clamp(pct, 0, 100);
            HasDeterminateProgress = true;
        }
        else
        {
            HasDeterminateProgress = false;
            ProgressPercent = 0;
        }
    }

    internal void MarkFinished(bool succeeded, bool cancelled, string? error)
    {
        ProgressText = "";
        HasDeterminateProgress = false;
        ProgressPercent = 0;
        WasCancelled = cancelled;
        if (succeeded)
        {
            ErrorMessage = null;
            State = DiskSpaceItemState.Done;
        }
        else
        {
            ErrorMessage = error ?? Localizer.Get(cancelled ? "DiskTreeOperationCancelled" : "DiskTreeOperationFailedTitle");
            State = DiskSpaceItemState.Failed;
        }
    }

    protected override Task RefreshCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
