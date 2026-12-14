using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal sealed class DiskSpaceCleanConfirmRow
{
    public DiskSpaceCleanConfirmRow(
        string name,
        string sizeText,
        bool requiresCaution,
        bool isSlow,
        string? note,
        bool isLast)
    {
        Name = name;
        SizeText = sizeText;
        RequiresCaution = requiresCaution;
        IsSlow = isSlow;
        Note = note?.Trim() ?? "";
        IsLast = isLast;
    }

    public string Name { get; }
    public string SizeText { get; }
    public bool RequiresCaution { get; }
    public bool IsSlow { get; }
    public string Note { get; }
    public bool HasNote => Note.Length > 0;
    public bool IsLast { get; }
}

internal sealed class DiskSpaceCleanConfirmViewModel
{
    public DiskSpaceCleanConfirmViewModel(IReadOnlyList<DiskSpaceCleanupItem> targets)
    {
        var ordered = targets
            .Select((item, index) => (Item: item, Index: index))
            .OrderByDescending(x => x.Item.RequiresCaution)
            .ThenByDescending(x => x.Item.ReclaimableBytes)
            .ThenBy(x => x.Index)
            .Select(x => x.Item)
            .ToList();

        var totalBytes = ordered.Sum(item => item.ReclaimableBytes);
        var isUpperBound = ordered.Any(item => item.IsReclaimableUpperBound && item.ReclaimableBytes > 0);
        CautionCount = ordered.Count(item => item.RequiresCaution);
        HasSlowItems = ordered.Any(item => item.IsSlow);

        var rows = new List<DiskSpaceCleanConfirmRow>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var item = ordered[i];
            var sizeText = item.IsReclaimableUpperBound && item.ReclaimableBytes > 0
                ? string.Format(Localizer.Get("DiskSpaceUpToSize"), ByteSize.Format(item.ReclaimableBytes))
                : ByteSize.Format(item.ReclaimableBytes);
            rows.Add(new DiskSpaceCleanConfirmRow(
                item.Name,
                sizeText,
                item.RequiresCaution,
                item.IsSlow,
                item.CleanupConfirmNote,
                isLast: i == ordered.Count - 1));
        }

        Rows = rows;
        TitleText = Localizer.Get("DiskSpaceCleanConfirmTitle");
        SubtitleText = Localizer.Get("DiskSpaceCleanConfirmSubtitle");
        TotalSizeText = ByteSize.Format(totalBytes);
        SummaryCaptionText = BuildSummaryCaption(ordered.Count, isUpperBound);
        CautionBannerText = CautionCount == 1
            ? Localizer.Get("DiskSpaceCleanConfirmCautionBannerSingle")
            : string.Format(Localizer.Get("DiskSpaceCleanConfirmCautionBannerPlural"), CautionCount);
        SlowFooterHintText = Localizer.Get("DiskSpaceCleanConfirmSlowHint");
        ConfirmButtonText = Localizer.Get("DiskSpaceCleanConfirmStart");
        CancelButtonText = Localizer.Get("DiskSpaceCleanConfirmCancel");
    }

    public string TitleText { get; }
    public string SubtitleText { get; }
    public string TotalSizeText { get; }
    public string SummaryCaptionText { get; }
    public int CautionCount { get; }
    public bool HasCautionItems => CautionCount > 0;
    public bool ShowCautionBanner => HasCautionItems && Rows.Count > 1;
    public string HeaderIconGlyph => HasCautionItems ? "\uE7BA" : "\uE74D";
    public string CautionBannerText { get; }
    public bool HasSlowItems { get; }
    public string SlowFooterHintText { get; }
    public string ConfirmButtonText { get; }
    public string CancelButtonText { get; }
    public bool IsConfirmDefault => !HasCautionItems;
    public IReadOnlyList<DiskSpaceCleanConfirmRow> Rows { get; }

    private static string BuildSummaryCaption(int count, bool isUpperBound)
    {
        var key = (isUpperBound, count == 1) switch
        {
            (true, true) => "DiskSpaceCleanConfirmCaptionUpToSingle",
            (true, false) => "DiskSpaceCleanConfirmCaptionUpToPlural",
            (false, true) => "DiskSpaceCleanConfirmCaptionSingle",
            (false, false) => "DiskSpaceCleanConfirmCaptionPlural",
        };
        return string.Format(Localizer.Get(key), count);
    }
}
