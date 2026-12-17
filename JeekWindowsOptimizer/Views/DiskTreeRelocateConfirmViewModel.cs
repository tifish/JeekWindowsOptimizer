using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal enum DiskTreeRelocateDialogResult
{
    Cancelled = 0,
    Confirmed = 1,
    JumpToDedicated = 2,
}

internal sealed record DiskTreeLockEntry(string PrimaryText, string SecondaryText, bool IsService, bool IsRunning);

internal sealed partial class DiskTreeRelocateConfirmViewModel : ObservableObject
{
    private readonly Func<string, DiskTreeOperationPlan>? _replanForDrive;
    private DiskTreeOperationPlan _currentPlan;

    public DiskTreeRelocateConfirmViewModel(
        DiskTreeOperationPlan initialPlan,
        IReadOnlyList<DriveOption> selectableDrives,
        Func<string, DiskTreeOperationPlan>? replanForDrive = null
    )
    {
        _currentPlan = initialPlan;
        _replanForDrive = replanForDrive;
        SelectableDrives = selectableDrives;

        IsRestoreMode = initialPlan.Action == DiskPathAction.Restore;
        IsRetargetMode = initialPlan.Action == DiskPathAction.Relocate && initialPlan.IsSourceJunction;
        IsStandardRelocateMode = !IsRestoreMode && !IsRetargetMode;

        // Build active process/service lock rows once from the initial checkLocks=true plan.
        var locks = new List<DiskTreeLockEntry>();
        foreach (var proc in initialPlan.Guard.LockingProcesses)
        {
            var label = !string.IsNullOrWhiteSpace(proc.ApplicationName)
                && !string.Equals(proc.ApplicationName, proc.ProcessName, StringComparison.OrdinalIgnoreCase)
                ? $"{proc.ApplicationName} ({proc.ProcessName}, PID {proc.ProcessId})"
                : $"{proc.ProcessName} (PID {proc.ProcessId})";
            locks.Add(new DiskTreeLockEntry(label, proc.ExecutablePath ?? proc.LockedSamplePath ?? "", IsService: false, IsRunning: true));
        }
        foreach (var svc in initialPlan.Guard.MatchingServices)
        {
            var stateText = Localizer.Get(svc.IsRunning ? "DiskTreeServiceRunning" : "DiskTreeServiceStopped");
            var label = !string.IsNullOrWhiteSpace(svc.DisplayName)
                ? $"{svc.DisplayName} ({svc.ServiceName})"
                : svc.ServiceName;
            locks.Add(new DiskTreeLockEntry(label, $"{stateText} · {svc.ImagePath}", IsService: true, IsRunning: svc.IsRunning));
        }
        LockEntries = locks;

        // Pick the drive matching the initial plan.
        if (!IsRestoreMode && selectableDrives.Count > 0)
        {
            var initialTargetRoot = !string.IsNullOrWhiteSpace(initialPlan.ResolvedTargetPath)
                ? Path.GetPathRoot(initialPlan.ResolvedTargetPath)
                : null;
            _selectedDrive = selectableDrives.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(initialTargetRoot)
                && string.Equals(d.Root, initialTargetRoot, StringComparison.OrdinalIgnoreCase))
                ?? selectableDrives[0];
        }

        // Dedicated migrator handling
        RouteKind = initialPlan.Route.Route;
        DedicatedItemNameKey = initialPlan.Route.DedicatedItemNameKey;
        DedicatedItemDisplayName = DiskTreeLocalizationHelper.LocalizeDedicatedItemName(initialPlan.Route);

        var isExactDedicatedDevCompatJunction = IsRetargetMode
            && RouteKind == RelocationRouteKind.DedicatedDeveloperCache
            && initialPlan.Route.DedicatedKind is { } dedicatedDevKind
            && new DeveloperCacheRelocationStorage().IsExactCompatJunction(
                dedicatedDevKind,
                initialPlan.SourcePath,
                initialPlan.CurrentJunctionTarget
            );

        IsWslBlocked = !IsRestoreMode && RouteKind == RelocationRouteKind.DedicatedWsl;
        IsDedicatedWithFallback = !IsRestoreMode
            && !isExactDedicatedDevCompatJunction
            && RouteKind is RelocationRouteKind.DedicatedDocker or RelocationRouteKind.DedicatedDeveloperCache;
        IsUserFolderShellRedirect = RouteKind == RelocationRouteKind.UserFolderShellRedirect;

        // Allow Junction fallback checkbox defaults to unchecked for dedicated migrators
        // so the user explicitly chooses either the native migrator or Junction fallback.
        _allowJunctionFallbackChecked = !IsDedicatedWithFallback;

        ApplyPlan(initialPlan);
    }

    public bool IsRestoreMode { get; }
    public bool IsRetargetMode { get; }
    public bool IsStandardRelocateMode { get; }

    public RelocationRouteKind RouteKind { get; }
    public string? DedicatedItemNameKey { get; }
    public string DedicatedItemDisplayName { get; }

    public bool IsWslBlocked { get; }
    public bool IsDedicatedWithFallback { get; }
    public bool IsUserFolderShellRedirect { get; }
    public bool ShowJumpToDedicatedButton => (IsWslBlocked || IsDedicatedWithFallback) && !string.IsNullOrWhiteSpace(DedicatedItemNameKey);
    public bool ShowRouteCallout => IsUserFolderShellRedirect || IsWslBlocked || IsDedicatedWithFallback;

    public IReadOnlyList<DriveOption> SelectableDrives { get; }
    public bool ShowDriveSelector => !IsRestoreMode && !IsWslBlocked && SelectableDrives.Count > 0;
    public IReadOnlyList<DiskTreeLockEntry> LockEntries { get; }
    public bool HasLockEntries => LockEntries.Count > 0;

    [ObservableProperty]
    private DriveOption? _selectedDrive;

    [ObservableProperty]
    private bool _allowJunctionFallbackChecked;

    [ObservableProperty]
    private string _mappedTargetPath = "";

    [ObservableProperty]
    private string _availableSpaceText = "";

    [ObservableProperty]
    private bool _hasSpaceWarning;

    [ObservableProperty]
    private string _spaceWarningText = "";

    [ObservableProperty]
    private bool _canConfirm;

    [ObservableProperty]
    private bool _isHighRisk;

    [ObservableProperty]
    private string _riskSummaryText = "";

    [ObservableProperty]
    private bool _hasValidationError;

    [ObservableProperty]
    private string _validationErrorText = "";

    private string SourceDriveLetter => DiskSpaceItemManager.GetDriveLetter(_currentPlan.SourcePath);

    public string TitleText =>
        IsRestoreMode ? DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeRestoreConfirmTitle"), SourceDriveLetter)
        : IsRetargetMode ? Localizer.Get("DiskTreeRetargetConfirmTitle")
        : Localizer.Get("DiskTreeRelocateConfirmTitle");

    public string SubtitleText =>
        IsRestoreMode ? DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeRestoreConfirmSubtitle"), SourceDriveLetter)
        : IsRetargetMode ? DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeRetargetConfirmSubtitle"), SourceDriveLetter)
        : Localizer.Get("DiskTreeRelocateConfirmSubtitle");

    public string HeaderIconGlyph =>
        IsWslBlocked || IsHighRisk ? "\uE7BA"
        : IsRestoreMode ? "\uE777"
        : "\uE8DE";

    public bool IsHeaderCaution => IsWslBlocked || IsHighRisk;

    public string SourcePath => _currentPlan.SourcePath;
    public string CurrentJunctionTarget => _currentPlan.CurrentJunctionTarget ?? "";
    public bool HasCurrentJunctionTarget => !string.IsNullOrWhiteSpace(CurrentJunctionTarget) && (IsRestoreMode || IsRetargetMode);

    public string RequiredSizeText => ByteSize.Format(_currentPlan.RequiredBytes);
    public string SizeCaptionText => Localizer.Get(IsRestoreMode ? "DiskTreeRestoreSizeCaption" : "DiskTreeRelocateSizeCaption");

    public string SourceLabelText => Localizer.Get(IsRestoreMode ? "DiskTreeConfirmRestoreAnchorLabel" : "DiskTreeConfirmSourceLabel");
    public string CurrentDataLabelText => Localizer.Get("DiskTreeConfirmCurrentDataLabel");
    public string TargetDriveLabelText => Localizer.Get("DiskTreeConfirmTargetDriveLabel");
    public string TargetPathLabelText => Localizer.Get("DiskTreeConfirmTargetPathLabel");
    public string AvailableSpaceLabelText => Localizer.Get("DiskTreeConfirmAvailableSpaceLabel");

    public string RouteCalloutTitle =>
        IsWslBlocked ? Localizer.Get("DiskTreeRouteWslTitle")
        : IsDedicatedWithFallback ? Localizer.Get("DiskTreeRouteDedicatedTitle")
        : Localizer.Get("DiskTreeRouteUserFolderTitle");

    public string RouteCalloutBody =>
        IsWslBlocked ? string.Format(Localizer.Get("DiskTreeRouteWslBody"), DedicatedItemDisplayName)
        : IsDedicatedWithFallback ? string.Format(Localizer.Get("DiskTreeRouteDedicatedBody"), DedicatedItemDisplayName)
        : Localizer.Get("DiskTreeRouteUserFolderBody");

    public string AllowJunctionFallbackText => Localizer.Get("DiskTreeAllowJunctionFallbackCheckbox");
    public string JumpToDedicatedButtonText =>
        IsWslBlocked ? Localizer.Get("DiskTreeJumpToWslMigrator") : Localizer.Get("DiskTreeJumpToDedicatedMigrator");

    public string RiskBannerTitle => Localizer.Get("DiskTreeHighRiskBannerTitle");
    public string LocksSectionHeader => Localizer.Get("DiskTreeLocksSectionHeader");

    public string CancelButtonText => Localizer.Get("DiskSpaceCleanConfirmCancel");
    public string ConfirmButtonText =>
        IsRestoreMode ? Localizer.Get("DiskTreeConfirmStartRestore")
        : IsRetargetMode ? Localizer.Get("DiskTreeConfirmStartRetarget")
        : Localizer.Get("DiskTreeConfirmStartRelocate");

    public bool IsConfirmDefault => CanConfirm && !IsHighRisk && !HasLockEntries && !IsDedicatedWithFallback;

    partial void OnSelectedDriveChanged(DriveOption? value)
    {
        if (value is null || _replanForDrive is null || IsRestoreMode)
            return;

        var replanned = _replanForDrive(value.Root);
        // Preserve runtime locks/services collected in the initial check.
        var mergedGuard = _currentPlan.Guard;
        var mergedPlan = replanned with { Guard = mergedGuard };
        ApplyPlan(mergedPlan);
    }

    partial void OnAllowJunctionFallbackCheckedChanged(bool value)
    {
        UpdateConfirmState();
    }

    private void ApplyPlan(DiskTreeOperationPlan plan)
    {
        _currentPlan = plan;
        MappedTargetPath = plan.ResolvedTargetPath ?? plan.Route.MappedTargetPath ?? "—";
        AvailableSpaceText = plan.AvailableBytes > 0
            ? ByteSize.Format(plan.AvailableBytes)
            : (SelectedDrive is { FreeBytes: > 0 } d ? ByteSize.Format(d.FreeBytes) : "—");

        var effectiveAvail = plan.AvailableBytes > 0 ? plan.AvailableBytes : (SelectedDrive?.FreeBytes ?? 0);
        HasSpaceWarning = effectiveAvail > 0 && plan.RequiredBytes > effectiveAvail;
        SpaceWarningText = HasSpaceWarning
            ? string.Format(Localizer.Get("DiskTreeInsufficientSpaceHint"), ByteSize.Format(plan.RequiredBytes), ByteSize.Format(effectiveAvail))
            : "";

        var riskReasons = DiskTreeLocalizationHelper.LocalizeGuardReasons(plan.Guard);
        IsHighRisk = plan.Guard.RequiresHighRiskConfirm || LockEntries.Count > 0;
        RiskSummaryText = string.Join("\n", riskReasons);

        // Filter out WSL message (already shown in dedicated callout) and duplicate insufficient-space error,
        // and localize remaining validation messages.
        var extraErrors = DiskTreeLocalizationHelper.LocalizePlanValidationErrors(
            plan,
            omitWslError: IsWslBlocked,
            omitSpaceError: HasSpaceWarning
        );
        HasValidationError = extraErrors.Count > 0;
        ValidationErrorText = string.Join("\n", extraErrors);

        UpdateConfirmState();
        OnPropertyChanged(nameof(HeaderIconGlyph));
        OnPropertyChanged(nameof(IsHeaderCaution));
    }

    private void UpdateConfirmState()
    {
        CanConfirm = !IsWslBlocked
            && !_currentPlan.Guard.IsBlocked
            && _currentPlan.CanProceed
            && !HasSpaceWarning
            && (!IsDedicatedWithFallback || AllowJunctionFallbackChecked);
        OnPropertyChanged(nameof(IsConfirmDefault));
    }
}
