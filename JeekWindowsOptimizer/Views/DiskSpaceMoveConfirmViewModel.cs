using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal sealed class DiskSpaceMoveConfirmRow
{
    public DiskSpaceMoveConfirmRow(
        string name,
        string sizeText,
        string sourcePath,
        string targetPath,
        bool requiresCaution,
        bool requiresReboot,
        string? note,
        bool isLast)
    {
        Name = name;
        SizeText = sizeText;
        SourcePath = sourcePath;
        TargetPath = targetPath;
        RequiresCaution = requiresCaution;
        RequiresReboot = requiresReboot;
        Note = note?.Trim() ?? "";
        IsLast = isLast;
    }

    public string Name { get; }
    public string SizeText { get; }
    public string SourcePath { get; }
    public string TargetPath { get; }
    public bool RequiresCaution { get; }
    public bool RequiresReboot { get; }
    public string Note { get; }
    public bool HasNote => Note.Length > 0;
    public bool IsLast { get; }
}

internal sealed class DiskSpaceMoveConfirmViewModel
{
    public DiskSpaceMoveConfirmViewModel() : this([], isRestore: false) { }

    public DiskSpaceMoveConfirmViewModel(IReadOnlyList<(DiskSpaceRelocationItem Item, DriveOption Drive)> moves)
        : this(moves.Select(m => (m.Item, (DriveOption?)m.Drive)).ToList(), isRestore: false) { }

    public static DiskSpaceMoveConfirmViewModel ForRestore(DiskSpaceRelocationItem item) =>
        new([(item, null)], isRestore: true);

    private DiskSpaceMoveConfirmViewModel(
        IReadOnlyList<(DiskSpaceRelocationItem Item, DriveOption? Drive)> targets,
        bool isRestore)
    {
        IsRestore = isRestore;

        var prepared = targets
            .Select((entry, index) =>
            {
                var (item, drive) = entry;
                var targetPath = drive is not null ? item.GetTargetPath(drive) : item.DefaultLocationText;
                var note = BuildNote(item, drive);
                var requiresCaution = note.Length > 0;
                return (
                    Item: item,
                    TargetPath: targetPath,
                    Note: note,
                    RequiresCaution: requiresCaution,
                    Index: index);
            })
            .OrderByDescending(x => x.RequiresCaution)
            .ThenByDescending(x => x.Item.SizeBytes ?? -1)
            .ThenBy(x => x.Index)
            .ToList();

        var hasKnownSize = prepared.Any(x => x.Item.SizeBytes is not null);
        var totalBytes = prepared.Sum(x => x.Item.SizeBytes ?? 0);
        CautionCount = prepared.Count(x => x.RequiresCaution);
        HasRebootItems = prepared.Any(x => x.Item.RequiresReboot);

        var rows = new List<DiskSpaceMoveConfirmRow>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            var entry = prepared[i];
            rows.Add(new DiskSpaceMoveConfirmRow(
                entry.Item.Name,
                entry.Item.SizeText,
                entry.Item.CurrentLocation,
                entry.TargetPath,
                entry.RequiresCaution,
                entry.Item.RequiresReboot,
                entry.Note,
                isLast: i == prepared.Count - 1));
        }

        Rows = rows;
        TitleText = isRestore
            ? Localizer.Get("DiskSpaceRestoreDefaultConfirmTitle")
            : rows.Count > 1
                ? Localizer.Get("DiskSpaceBatchMoveConfirmTitle")
                : Localizer.Get("DiskSpaceMoveConfirmTitle");
        SubtitleText = Localizer.Get(isRestore
            ? "DiskSpaceRestoreDefaultConfirmSubtitle"
            : "DiskSpaceMoveConfirmSubtitle");
        TotalSizeText = hasKnownSize ? ByteSize.Format(totalBytes) : "—";
        SummaryCaptionText = BuildSummaryCaption(rows.Count, isRestore);
        CautionBannerText = CautionCount == 1
            ? Localizer.Get("DiskSpaceMoveConfirmCautionBannerSingle")
            : string.Format(Localizer.Get("DiskSpaceMoveConfirmCautionBannerPlural"), CautionCount);
        RebootFooterHintText = Localizer.Get(rows.Count == 1
            ? "DiskSpaceMoveConfirmRebootHintSingle"
            : "DiskSpaceMoveConfirmRebootHintPlural");
        ConfirmButtonText = Localizer.Get(isRestore
            ? "DiskSpaceRestoreConfirmStart"
            : "DiskSpaceMoveConfirmStart");
        CancelButtonText = Localizer.Get("DiskSpaceCleanConfirmCancel");
    }

    public bool IsRestore { get; }
    public string TitleText { get; }
    public string SubtitleText { get; }
    public string TotalSizeText { get; }
    public string SummaryCaptionText { get; }
    public int CautionCount { get; }
    public bool HasCautionItems => CautionCount > 0;
    public bool ShowCautionBanner => HasCautionItems && Rows.Count > 1;
    public string HeaderIconGlyph => HasCautionItems ? "\uE7BA" : IsRestore ? "\uE777" : "\uE8DE";
    public string CautionBannerText { get; }
    public bool HasRebootItems { get; }
    public string RebootFooterHintText { get; }
    public string ConfirmButtonText { get; }
    public string CancelButtonText { get; }
    public bool IsConfirmDefault => !HasCautionItems;
    public IReadOnlyList<DiskSpaceMoveConfirmRow> Rows { get; }

    private static string BuildNote(DiskSpaceRelocationItem item, DriveOption? drive)
    {
        var notice = item.MoveNotice.Trim();
        var hasTargetContent = drive is not null && item.TargetHasContent(drive);
        if (!hasTargetContent)
            return notice;

        var targetNote = Localizer.Get("DiskSpaceMoveTargetExistsNote").Trim();
        return notice.Length > 0 ? $"{targetNote}\n{notice}" : targetNote;
    }

    private static string BuildSummaryCaption(int count, bool isRestore)
    {
        if (isRestore)
            return Localizer.Get("DiskSpaceRestoreConfirmCaptionSingle");

        var key = count == 1
            ? "DiskSpaceMoveConfirmCaptionSingle"
            : "DiskSpaceMoveConfirmCaptionPlural";
        return string.Format(Localizer.Get(key), count);
    }
}
