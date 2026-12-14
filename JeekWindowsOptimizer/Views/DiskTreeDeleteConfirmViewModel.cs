using CommunityToolkit.Mvvm.ComponentModel;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal sealed partial class DiskTreeDeleteConfirmViewModel : ObservableObject
{
    private readonly DiskTreeOperationPlan _plan;
    private readonly long _junctionTargetBytes;

    public DiskTreeDeleteConfirmViewModel(
        DiskTreeOperationPlan plan,
        bool isDirectory,
        int fileCount,
        int dirCount,
        long junctionTargetBytes = 0
    )
    {
        _plan = plan;
        IsDirectory = isDirectory;
        FileCount = fileCount;
        DirCount = dirCount;
        IsSourceJunction = plan.IsSourceJunction;
        _junctionTargetBytes = Math.Max(0, junctionTargetBytes);

        // Relocated junction defaults to LinkOnly (safe default preserving target drive data).
        _isDeleteLinkOnly = true;
        _isDeleteLinkAndTarget = false;

        var locks = new List<DiskTreeLockEntry>();
        foreach (var proc in plan.Guard.LockingProcesses)
        {
            var label = !string.IsNullOrWhiteSpace(proc.ApplicationName)
                && !string.Equals(proc.ApplicationName, proc.ProcessName, StringComparison.OrdinalIgnoreCase)
                ? $"{proc.ApplicationName} ({proc.ProcessName}, PID {proc.ProcessId})"
                : $"{proc.ProcessName} (PID {proc.ProcessId})";
            locks.Add(new DiskTreeLockEntry(label, proc.ExecutablePath ?? proc.LockedSamplePath ?? "", IsService: false, IsRunning: true));
        }
        foreach (var svc in plan.Guard.MatchingServices)
        {
            var stateText = Localizer.Get(svc.IsRunning ? "DiskTreeServiceRunning" : "DiskTreeServiceStopped");
            var label = !string.IsNullOrWhiteSpace(svc.DisplayName)
                ? $"{svc.DisplayName} ({svc.ServiceName})"
                : svc.ServiceName;
            locks.Add(new DiskTreeLockEntry(label, $"{stateText} · {svc.ImagePath}", IsService: true, IsRunning: svc.IsRunning));
        }
        LockEntries = locks;

        // Build localized risk summary (deduplicated).
        var reasons = new List<string>();
        if (plan.Guard.RequiresHighRiskConfirm)
        {
            foreach (var r in DiskTreeLocalizationHelper.LocalizeGuardReasons(plan.Guard))
            {
                if (!reasons.Exists(existing => string.Equals(existing, r, StringComparison.Ordinal)))
                    reasons.Add(r);
            }
        }
        RiskSummaryText = string.Join("\n", reasons);

        var localizedErrors = DiskTreeLocalizationHelper.LocalizePlanValidationErrors(plan);
        ValidationErrorText = string.Join("\n", localizedErrors);
        HasValidationError = localizedErrors.Count > 0;
        CanConfirm = !plan.Guard.IsBlocked && plan.CanProceed;
    }

    public bool IsDirectory { get; }
    public int FileCount { get; }
    public int DirCount { get; }
    public bool IsSourceJunction { get; }
    public IReadOnlyList<DiskTreeLockEntry> LockEntries { get; }
    public bool HasLockEntries => LockEntries.Count > 0;
    public bool CanConfirm { get; }
    public bool HasValidationError { get; }
    public string ValidationErrorText { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedJunctionDeleteMode))]
    [NotifyPropertyChangedFor(nameof(ReclaimSizeText))]
    [NotifyPropertyChangedFor(nameof(SummaryCaptionText))]
    [NotifyPropertyChangedFor(nameof(ConfirmButtonText))]
    [NotifyPropertyChangedFor(nameof(IsHighRisk))]
    [NotifyPropertyChangedFor(nameof(ShowRiskBanner))]
    [NotifyPropertyChangedFor(nameof(EffectiveRiskText))]
    [NotifyPropertyChangedFor(nameof(IsConfirmDefault))]
    private bool _isDeleteLinkOnly;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedJunctionDeleteMode))]
    [NotifyPropertyChangedFor(nameof(ReclaimSizeText))]
    [NotifyPropertyChangedFor(nameof(SummaryCaptionText))]
    [NotifyPropertyChangedFor(nameof(ConfirmButtonText))]
    [NotifyPropertyChangedFor(nameof(IsHighRisk))]
    [NotifyPropertyChangedFor(nameof(ShowRiskBanner))]
    [NotifyPropertyChangedFor(nameof(EffectiveRiskText))]
    [NotifyPropertyChangedFor(nameof(IsConfirmDefault))]
    private bool _isDeleteLinkAndTarget;

    partial void OnIsDeleteLinkOnlyChanged(bool value)
    {
        if (value && IsDeleteLinkAndTarget)
            IsDeleteLinkAndTarget = false;
    }

    partial void OnIsDeleteLinkAndTargetChanged(bool value)
    {
        if (value && IsDeleteLinkOnly)
            IsDeleteLinkOnly = false;
    }

    public JunctionDeleteMode SelectedJunctionDeleteMode =>
        !IsSourceJunction ? JunctionDeleteMode.Unspecified
        : IsDeleteLinkAndTarget ? JunctionDeleteMode.LinkAndTarget
        : JunctionDeleteMode.LinkOnly;

    private string SourceDriveLetter => DiskSpaceItemManager.GetDriveLetter(_plan.SourcePath);

    public string TitleText =>
        IsSourceJunction ? Localizer.Get("DiskTreeDeleteJunctionConfirmTitle")
        : IsDirectory ? Localizer.Get("DiskTreeDeleteDirConfirmTitle")
        : Localizer.Get("DiskTreeDeleteFileConfirmTitle");

    public string SubtitleText =>
        IsSourceJunction
            ? DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeDeleteJunctionConfirmSubtitle"), SourceDriveLetter)
            : Localizer.Get("DiskTreeDeletePermanentSubtitle");

    public string TargetPath => _plan.SourcePath;
    public string JunctionTargetPath => _plan.CurrentJunctionTarget ?? "";
    public bool HasJunctionTargetPath => IsSourceJunction && !string.IsNullOrWhiteSpace(JunctionTargetPath);

    public string PathLabelText => Localizer.Get("DiskTreeConfirmPathLabel");
    public string JunctionTargetLabelText => Localizer.Get("DiskTreeConfirmCurrentDataLabel");
    public string ScopeLabelText => Localizer.Get("DiskTreeConfirmScopeLabel");

    public string ScopeValueText =>
        IsSourceJunction ? Localizer.Get("DiskTreeDeleteJunctionScope")
        : IsDirectory ? string.Format(Localizer.Get("DiskTreeItemCountTooltip"), FileCount, DirCount)
        : Localizer.Get("DiskTreeDeleteSingleFileScope");

    public string ReclaimSizeText =>
        IsSourceJunction
            ? (IsDeleteLinkAndTarget && _junctionTargetBytes > 0 ? ByteSize.Format(_junctionTargetBytes) : "0 B")
            : ByteSize.Format(_plan.RequiredBytes);

    public string SummaryCaptionText =>
        IsSourceJunction
            ? Localizer.Get(IsDeleteLinkAndTarget ? "DiskTreeDeleteCaptionTargetDrive" : "DiskTreeDeleteCaptionLinkOnly")
            : Localizer.Get("DiskTreeDeleteCaptionPermanent");

    public string JunctionModeSectionHeader => Localizer.Get("DiskTreeDeleteJunctionModeHeader");
    public string LinkOnlyOptionTitle =>
        DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeDeleteLinkOnlyTitle"), SourceDriveLetter);
    public string LinkOnlyOptionSubtitle =>
        DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeDeleteLinkOnlySubtitle"), SourceDriveLetter, JunctionTargetPath);
    public string LinkAndTargetOptionTitle => Localizer.Get("DiskTreeDeleteLinkAndTargetTitle");
    public string LinkAndTargetOptionSubtitle =>
        _junctionTargetBytes > 0
            ? DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeDeleteLinkAndTargetSubtitleWithSize"), SourceDriveLetter, JunctionTargetPath, ByteSize.Format(_junctionTargetBytes))
            : DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeDeleteLinkAndTargetSubtitle"), SourceDriveLetter, JunctionTargetPath);

    public string RiskBannerTitle => Localizer.Get("DiskTreeHighRiskBannerTitle");
    public string LocksSectionHeader => Localizer.Get("DiskTreeLocksSectionHeader");
    public string RiskSummaryText { get; }

    public bool IsHighRisk =>
        _plan.Guard.RequiresHighRiskConfirm
        || HasLockEntries
        || (IsSourceJunction && IsDeleteLinkAndTarget);

    public bool ShowRiskBanner =>
        !string.IsNullOrWhiteSpace(EffectiveRiskText) || HasLockEntries;

    public string EffectiveRiskText
    {
        get
        {
            if (IsSourceJunction && IsDeleteLinkAndTarget)
            {
                var extra = DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeGuardDeleteRelocatedTarget"), SourceDriveLetter);
                return string.IsNullOrWhiteSpace(RiskSummaryText)
                    ? extra
                    : RiskSummaryText + "\n" + extra;
            }
            return RiskSummaryText;
        }
    }

    public bool FocusCancelByDefault => IsHighRisk || HasLockEntries || !IsSourceJunction;
    public bool IsConfirmDefault => false; // Permanent deletion is never accidentally triggered by bare Enter.

    public string CancelButtonText => Localizer.Get("DiskSpaceCleanConfirmCancel");
    public string ConfirmButtonText =>
        IsSourceJunction && IsDeleteLinkOnly
            ? Localizer.Get("DiskTreeConfirmRemoveLinkOnly")
            : Localizer.Get("DiskTreeConfirmPermanentDelete");
}
