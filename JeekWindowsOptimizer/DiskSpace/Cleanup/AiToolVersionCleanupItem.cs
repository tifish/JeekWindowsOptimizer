namespace JeekWindowsOptimizer;

/// <summary>
///     Cleans historical versions and updater leftovers for AI CLI and developer tools,
///     always retaining the active/latest version and skipping locked files without failing.
/// </summary>
public sealed class AiToolVersionCleanupItem : DiskSpaceCleanupItem
{
    public override string GroupNameKey => DeveloperCacheCleanupItem.DeveloperGroup;
    public override string NameKey => "AiTool" + Kind + "CleanupName";
    public override string DescriptionKey => "AiTool" + Kind + "CleanupDescription";
    protected override bool DefaultChecked => true;
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool IsDiscoveredAfterScan => TargetPaths.Count > 0;

    public string Kind { get; }
    public IReadOnlyList<string> TargetPaths { get; private set; } = [];
    private readonly AiToolVersionCleanup _cleanup;

    public AiToolVersionCleanupItem(string kind)
        : this(kind, new AiToolVersionCleanup())
    { }

    internal AiToolVersionCleanupItem(string kind, AiToolVersionCleanup cleanup)
    {
        if (!AiToolVersionCleanup.Kinds.Contains(kind))
            throw new ArgumentException("Unknown AI tool cleanup kind: " + kind, nameof(kind));
        Kind = kind;
        _cleanup = cleanup;
        SetAvailable(false);
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var bytes = _cleanup.Measure(Kind, cancellationToken, out var displayPaths);
        TargetPaths = displayPaths;
        return Task.FromResult(bytes);
    }

    protected override Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        CleanupProgress.BeginActiveCleaning();
        _cleanup.Clean(Kind, cancellationToken);
        return Task.FromResult(true);
    }

    protected override string BuildStatusText()
    {
        var status = base.BuildStatusText();
        if (status.Length > 0)
            return status;
        return State == DiskSpaceItemState.Scanned && TargetPaths.Count > 0
            ? string.Join(Environment.NewLine, TargetPaths)
            : "";
    }
}
