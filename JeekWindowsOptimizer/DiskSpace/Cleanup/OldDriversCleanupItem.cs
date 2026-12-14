using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class OldDriversCleanupItem : DiskSpaceCleanupItem
{
    public override string NameKey => "OldDriversCleanupName";
    public override string DescriptionKey => "OldDriversCleanupDescription";
    protected override bool DefaultChecked => false;
    public override bool RequiresCaution => true;
    public override string CleanupConfirmNote => Localizer.Get("OldDriversConfirmNote");

    protected override async Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var packages = await DriverStoreCleanup.Candidates(cancellationToken);
        return packages.Select(p => p.Directory).Distinct(StringComparer.OrdinalIgnoreCase)
            .Sum(path => FileSystemCleaner.GetDirectorySize(path, cancellationToken));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        // Enumerate once at deletion time: re-enumerating per package spawns pnputil again for
        // every candidate, and PnPUtil supplies the final in-use guard for each deletion anyway.
        CleanupProgress.SetPreparingDetail("DiskSpacePreparingDrivers");
        var candidates = await DriverStoreCleanup.Candidates(cancellationToken);
        var complete = true;
        var total = candidates.Count;
        if (total > 0)
            CleanupProgress.SetStepProgress(0, total);
        for (var i = 0; i < total; i++)
        {
            var package = candidates[i];
            await PauseGate.WaitCurrentIfPausedAsync(cancellationToken);
            try
            {
                await CleanupCommand.Run("pnputil.exe", DriverStoreCleanup.DeleteArguments(package.Published), cancellationToken);
            }
            catch (IOException)
            {
                // A package that became busy or in use must not discard the packages already removed.
                complete = false;
            }
            CleanupProgress.SetStepProgress(i + 1, total);
        }
        return complete;
    }
}
