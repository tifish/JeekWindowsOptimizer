using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Startup;

namespace JeekWindowsOptimizer.Views;

internal sealed class StartupCleanOrphanedConfirmRow
{
    public StartupCleanOrphanedConfirmRow(
        string name,
        string kindText,
        string locationText,
        string missingPathText,
        bool requiresCaution,
        string? note,
        bool isLast)
    {
        Name = name;
        KindText = kindText;
        LocationText = locationText;
        MissingPathText = missingPathText;
        RequiresCaution = requiresCaution;
        Note = note?.Trim() ?? "";
        IsLast = isLast;
    }

    public string Name { get; }
    public string KindText { get; }
    public string LocationText { get; }
    public string MissingPathText { get; }
    public bool RequiresCaution { get; }
    public string Note { get; }
    public bool HasNote => Note.Length > 0;
    public bool IsLast { get; }
}

internal sealed class StartupCleanOrphanedConfirmViewModel
{
    public StartupCleanOrphanedConfirmViewModel() : this([]) { }

    public StartupCleanOrphanedConfirmViewModel(IReadOnlyList<StartupItem> targets)
    {
        var kindRank = new Dictionary<StartupItemKind, int>(StartupItemManager.KindOrder.Length);
        for (var i = 0; i < StartupItemManager.KindOrder.Length; i++)
            kindRank[StartupItemManager.KindOrder[i]] = i;

        var prepared = targets
            .Select((item, index) =>
            {
                var driverTarget = item.DeleteTarget as ServiceDeleteTarget;
                var requiresCaution = driverTarget is { RequiresHighRiskBootDriverConfirmation: true };
                var note = requiresCaution ? BuildHighRiskDriverNote(driverTarget!) : "";
                return (
                    Item: item,
                    RequiresCaution: requiresCaution,
                    Note: note,
                    KindRank: kindRank.GetValueOrDefault(item.Kind, int.MaxValue),
                    Index: index);
            })
            .OrderByDescending(x => x.RequiresCaution)
            .ThenBy(x => x.KindRank)
            .ThenBy(x => x.Index)
            .ToList();

        CautionCount = prepared.Count(x => x.RequiresCaution);

        var locationLabel = Localizer.Get("StartupCleanMissingConfirmLocationLabel");
        var missingPathLabel = Localizer.Get("StartupCleanMissingConfirmMissingPathLabel");

        var rows = new List<StartupCleanOrphanedConfirmRow>(prepared.Count);
        for (var i = 0; i < prepared.Count; i++)
        {
            var entry = prepared[i];
            rows.Add(new StartupCleanOrphanedConfirmRow(
                entry.Item.DisplayName,
                Localizer.Get(StartupItem.KindNameKeyOf(entry.Item.Kind)),
                locationLabel + entry.Item.Location,
                missingPathLabel + entry.Item.ImagePath,
                entry.RequiresCaution,
                entry.Note,
                isLast: i == prepared.Count - 1));
        }

        Rows = rows;
        TitleText = Localizer.Get("StartupCleanMissingConfirmTitle");
        SubtitleText = Localizer.Get("StartupCleanMissingConfirmSubtitle");
        TotalCountText = rows.Count.ToString();
        SummaryCaptionText = Localizer.Get(rows.Count == 1
            ? "StartupCleanMissingConfirmCaptionSingle"
            : "StartupCleanMissingConfirmCaptionPlural");
        CautionBannerText = CautionCount == 1
            ? Localizer.Get("StartupCleanMissingConfirmCautionBannerSingle")
            : string.Format(Localizer.Get("StartupCleanMissingConfirmCautionBannerPlural"), CautionCount);
        FooterHintText = Localizer.Get("StartupCleanMissingConfirmFooterHint");
        ConfirmButtonText = Localizer.Get("StartupCleanMissingConfirmStart");
        CancelButtonText = Localizer.Get("DiskSpaceCleanConfirmCancel");
    }

    public string TitleText { get; }
    public string SubtitleText { get; }
    public string TotalCountText { get; }
    public string SummaryCaptionText { get; }
    public int CautionCount { get; }
    public bool HasCautionItems => CautionCount > 0;
    public bool ShowCautionBanner => HasCautionItems;
    public string HeaderIconGlyph => HasCautionItems ? "\uE7BA" : "\uE74D";
    public string CautionBannerText { get; }
    public string FooterHintText { get; }
    public string ConfirmButtonText { get; }
    public string CancelButtonText { get; }
    public bool IsConfirmDefault => !HasCautionItems;
    public IReadOnlyList<StartupCleanOrphanedConfirmRow> Rows { get; }

    private static string BuildHighRiskDriverNote(ServiceDeleteTarget driverTarget)
    {
        var startText = driverTarget.BootDriverStartType switch
        {
            0 => "Boot (0)",
            1 => "System (1)",
            int other => other.ToString(),
            null => "Boot/System",
        };
        var groupText = string.IsNullOrWhiteSpace(driverTarget.LoadOrderGroup)
            ? "-"
            : driverTarget.LoadOrderGroup;

        return string.Format(
            Localizer.Get("StartupCleanMissingConfirmDriverNote"),
            startText,
            groupText);
    }
}
