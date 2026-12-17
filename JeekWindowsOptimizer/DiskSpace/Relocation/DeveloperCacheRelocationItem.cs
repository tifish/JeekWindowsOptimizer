using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

/// <summary>
///     Relocates a developer cache/store to another NTFS drive (<c>&lt;Drive&gt;:\UserProfile\&lt;RelativePath&gt;</c>)
///     using the tool's official environment variable or configuration file, and supports
///     restoring it back to the default user-profile location.
/// </summary>
public sealed class DeveloperCacheRelocationItem : DiskSpaceRelocationItem
{
    public new const string DeveloperRelocationGroup = DiskSpaceRelocationItem.DeveloperRelocationGroup;
    public new const string GameEngineRelocationGroup = DiskSpaceRelocationItem.GameEngineRelocationGroup;

    private readonly DeveloperCacheRelocationStorage _storage;
    private string _defaultLocation;

    public string Kind { get; }
    internal string? EnvVarName => DeveloperCacheRelocationStorage.GetSpec(Kind).EnvVarName;
    internal bool LastMoveCreatedCompatJunction { get; private set; }

    public override string GroupNameKey => DeveloperCacheRelocationStorage.GetSpec(Kind).GroupNameKey;
    public override string NameKey => "DeveloperRelocation" + Kind + "Name";
    public override string DescriptionKey => "DeveloperRelocation" + Kind + "Description";
    public override string DefaultLocationText => _defaultLocation;

    public override bool IsAtDefaultLocation =>
        _storage.IsAtDefaultLocation(Kind, CurrentLocation);

    public override string MoveNotice
    {
        get
        {
            var spec = DeveloperCacheRelocationStorage.GetSpec(Kind);
            var baseNotice = Localizer.Get(
                spec.GroupNameKey == GameEngineRelocationGroup
                    ? "GameEngineRelocationEnvNotice"
                    : spec.JunctionOnly
                        ? "DeveloperRelocationJunctionOnlyNotice"
                        : spec.EnvVarName is not null
                            ? "DeveloperRelocationEnvNotice"
                            : "DeveloperRelocationMavenNotice"
            );
            var ssdHint = Localizer.Get(
                spec.IsHeavyBuildCache
                    ? "DeveloperRelocationSsdRecommended"
                    : "DeveloperRelocationHddAcceptable"
            );
            return baseNotice + "\n" + ssdHint;
        }
    }

    public DeveloperCacheRelocationItem(string kind)
        : this(kind, new DeveloperCacheRelocationStorage())
    { }

    internal DeveloperCacheRelocationItem(string kind, DeveloperCacheRelocationStorage storage)
    {
        _ = DeveloperCacheRelocationStorage.GetSpec(kind);
        Kind = kind;
        _storage = storage;
        _defaultLocation = storage.GetDefaultLocation(kind);
    }

    public override string GetTargetPath(DriveOption drive) =>
        _storage.GetTargetPath(Kind, drive.Root);

    protected override async Task RefreshCoreAsync(CancellationToken cancellationToken)
    {
        var result = await Task.Run(() =>
        {
            var defaultLoc = _storage.GetDefaultLocation(Kind);
            var (current, _) = _storage.ResolveCurrent(Kind);
            var size = _storage.Measure(Kind, current, cancellationToken);
            return (defaultLoc, current, size);
        }, cancellationToken);

        _defaultLocation = result.defaultLoc;
        CurrentLocation = result.current;
        IsOnSystemDrive = DiskSpaceItemManager.IsOnSystemDrive(CurrentLocation);
        SizeBytes = result.size;
        OnPropertyChanged(nameof(DefaultLocationText));
        OnPropertyChanged(nameof(IsAtDefaultLocation));
        OnPropertyChanged(nameof(CanRestoreDefault));
    }

    public override Task<(bool Succeeded, string? Error)> CheckAsync(
        DriveOption drive,
        CancellationToken cancellationToken = default
    )
    {
        return Task.Run<(bool, string?)>(() =>
        {
            try
            {
                _storage.ValidateMove(Kind, CurrentLocation, GetTargetPath(drive), isRestore: false, SizeBytes ?? 0);
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }, cancellationToken);
    }

    protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(
        DriveOption drive,
        CancellationToken cancellationToken
    )
    {
        return RunMoveAsync(GetTargetPath(drive), isRestore: false, cancellationToken);
    }

    protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(
        CancellationToken cancellationToken
    )
    {
        var defaultTarget = _storage.GetDefaultLocation(Kind);
        return RunMoveAsync(defaultTarget, isRestore: true, cancellationToken);
    }

    private async Task<(bool Succeeded, string? Error)> RunMoveAsync(
        string target,
        bool isRestore,
        CancellationToken cancellationToken
    )
    {
        var source = CurrentLocation;
        var progress = new Progress<DeveloperCacheRelocationStorage.ProgressUpdate>(update =>
            ReportProgress(update.Text, update.Percent, update.TransferredBytes)
        );
        LastMoveCreatedCompatJunction = false;
        try
        {
            var moveResult = await Task.Run(
                () => _storage.MoveAsync(Kind, source, target, isRestore, progress, cancellationToken),
                cancellationToken
            );
            LastMoveCreatedCompatJunction = moveResult.CompatJunctionActive;
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, Localizer.Get("UserFolderMoveCancelled"));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            var (now, _) = _storage.ResolveCurrent(Kind);
            _defaultLocation = _storage.GetDefaultLocation(Kind);
            CurrentLocation = now;
            IsOnSystemDrive = DiskSpaceItemManager.IsOnSystemDrive(now);
            OnPropertyChanged(nameof(DefaultLocationText));
            OnPropertyChanged(nameof(IsAtDefaultLocation));
            OnPropertyChanged(nameof(CanRestoreDefault));
        }
    }
}
