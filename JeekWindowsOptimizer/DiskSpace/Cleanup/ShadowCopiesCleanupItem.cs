using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class ShadowCopiesCleanupItem : DiskSpaceCleanupItem
{
    public override string NameKey => "ShadowCopiesCleanupName";
    public override string DescriptionKey => "ShadowCopiesCleanupDescription";
    protected override bool DefaultChecked => false;
    public override bool RequiresCaution => true;
    public override string CleanupConfirmNote => Localizer.Get("ShadowCopiesConfirmNote");
    public override bool CanClean => SnapshotCount > 1;

    private int _scannedSnapshotCount;

    // Total shadow storage in use; the newest snapshot is kept.
    public override bool IsReclaimableUpperBound => true;
    public int SnapshotCount { get; private set; }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        _scannedSnapshotCount = ShadowCopyStorage.List(cancellationToken).Count;
        return Task.FromResult(ShadowCopyStorage.UsedBytes(cancellationToken));
    }

    protected override void OnScanCompletedOnUi()
    {
        SnapshotCount = _scannedSnapshotCount;
        OnPropertyChanged(nameof(SnapshotCount));
        OnPropertyChanged(nameof(CanClean));
        OnPropertyChanged(nameof(ReclaimableBytes));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        CleanupProgress.SetPreparingDetail("DiskSpacePreparingSnapshots");
        var candidates = ShadowCopyStorage.KeepNewest(ShadowCopyStorage.List(cancellationToken));
        var complete = true;
        var total = candidates.Count;
        if (total > 0)
            CleanupProgress.SetStepProgress(0, total);
        for (var i = 0; i < total; i++)
        {
            var snapshot = candidates[i];
            await PauseGate.WaitCurrentIfPausedAsync(cancellationToken);
            // Revalidate each ID: another process may have removed the latest snapshot meanwhile.
            if (!ShadowCopyStorage.KeepNewest(ShadowCopyStorage.List(cancellationToken)).Any(s => s.Id == snapshot.Id))
            {
                CleanupProgress.SetStepProgress(i + 1, total);
                continue;
            }
            try
            {
                await CleanupCommand.Run("vssadmin.exe", "delete shadows /shadow=" + snapshot.Id + " /quiet", cancellationToken);
            }
            catch (IOException)
            {
                // A snapshot in use by a backup must not discard the snapshots already deleted.
                complete = false;
            }
            CleanupProgress.SetStepProgress(i + 1, total);
        }
        return complete;
    }
}
