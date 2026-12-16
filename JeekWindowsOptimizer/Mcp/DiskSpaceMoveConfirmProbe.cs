using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class DiskSpaceMoveConfirmProbe
{
    private static void Check(bool condition, string message) =>
        DiskSpaceCleanupProbe.Require(condition, message);

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static void CheckButtonLabel(Button button, string scenario)
    {
        var text = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible);
        var label = Bounds(text, button);
        var box = new Rect(button.Bounds.Size);
        Check(Math.Abs(label.Center.X - box.Center.X) <= 1.2
            && Math.Abs(label.Center.Y - box.Center.Y) <= 1.2
            && box.Inflate(0.5).Contains(label)
            && text.TextLayout.Width <= label.Width + 1
            && text.TextLayout.Height <= label.Height + 1
            && !text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
            $"{scenario}: button '{button.Name}' clipped/misaligned: label={label} box={box}");
    }

    private static void CheckTextNotOverflowed(TextBlock textBlock, Control container, string scenario, string label)
    {
        var rect = Bounds(textBlock, container);
        Check(rect.Width > 0 && rect.Height > 0
            && textBlock.TextLayout.Width <= rect.Width + 1.5
            && textBlock.TextLayout.Height <= rect.Height + 1.5
            && !textBlock.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
            $"{scenario}: {label} clipped/overflowed: rect={rect} layout={textBlock.TextLayout.Width:0.#}x{textBlock.TextLayout.Height:0.#}");
    }

    private static void VerifyDialogLayout(DiskSpaceMoveConfirmWindow dialog, string scenario)
    {
        var vm = dialog.ViewModel;
        var winRect = new Rect(dialog.ClientSize);
        Check(winRect.Width is >= 460 and <= 640 && winRect.Height is >= 180 and <= 602,
            $"{scenario}: unexpected dialog client size {winRect}");

        var header = dialog.FindControl<Grid>("DialogHeader")!;
        var title = dialog.FindControl<TextBlock>("DialogTitleText")!;
        var subtitle = dialog.FindControl<TextBlock>("DialogSubtitleText")!;
        var summary = dialog.FindControl<StackPanel>("SummaryMetricsPanel")!;
        var totalSize = dialog.FindControl<TextBlock>("TotalSizeText")!;
        var summaryCaption = dialog.FindControl<TextBlock>("SummaryCaptionText")!;
        var cautionBanner = dialog.FindControl<Border>("CautionBanner")!;
        var itemsCard = dialog.FindControl<Border>("ItemsCard")!;
        var scrollViewer = dialog.FindControl<ScrollViewer>("ItemsScrollViewer")!;
        var footer = dialog.FindControl<Border>("DialogFooter")!;
        var rebootHint = dialog.FindControl<StackPanel>("RebootHintPanel")!;
        var cancelBtn = dialog.FindControl<Button>("CancelButton")!;
        var confirmBtn = dialog.FindControl<Button>("ConfirmButton")!;

        var headerRect = Bounds(header, dialog);
        var itemsRect = Bounds(itemsCard, dialog);
        var footerRect = Bounds(footer, dialog);

        Check(winRect.Inflate(1).Contains(headerRect)
            && winRect.Inflate(1).Contains(itemsRect)
            && winRect.Inflate(1).Contains(footerRect),
            $"{scenario}: sections outside window bounds win={winRect} header={headerRect} items={itemsRect} footer={footerRect}");

        var titleRect = Bounds(title, dialog);
        var subtitleRect = Bounds(subtitle, dialog);
        var summaryRect = Bounds(summary, dialog);
        Check(titleRect.Right <= summaryRect.Left + 0.5 && subtitleRect.Right <= summaryRect.Left + 0.5,
            $"{scenario}: header text overlaps summary metrics title={titleRect} subtitle={subtitleRect} summary={summaryRect}");

        CheckTextNotOverflowed(title, dialog, scenario, "title");
        CheckTextNotOverflowed(subtitle, dialog, scenario, "subtitle");
        CheckTextNotOverflowed(totalSize, dialog, scenario, "totalSize");
        CheckTextNotOverflowed(summaryCaption, dialog, scenario, "summaryCaption");

        Check(cautionBanner.IsVisible == vm.ShowCautionBanner,
            $"{scenario}: CautionBanner visibility={cautionBanner.IsVisible}, expected={vm.ShowCautionBanner}");
        if (vm.ShowCautionBanner)
        {
            var bannerRect = Bounds(cautionBanner, dialog);
            Check(bannerRect.Top >= headerRect.Bottom - 0.5 && bannerRect.Bottom <= itemsRect.Top + 0.5,
                $"{scenario}: CautionBanner overlaps header/items banner={bannerRect} header={headerRect} items={itemsRect}");
            var bannerText = dialog.FindControl<TextBlock>("CautionBannerText")!;
            CheckTextNotOverflowed(bannerText, dialog, scenario, "cautionBannerText");
        }
        else
        {
            Check(itemsRect.Top >= headerRect.Bottom - 0.5,
                $"{scenario}: ItemsCard overlaps header header={headerRect} items={itemsRect}");
        }

        Check(footerRect.Top >= itemsRect.Bottom - 0.5,
            $"{scenario}: DialogFooter overlaps ItemsCard items={itemsRect} footer={footerRect}");

        Check(rebootHint.IsVisible == vm.HasRebootItems,
            $"{scenario}: RebootHintPanel visibility={rebootHint.IsVisible}, expected={vm.HasRebootItems}");

        var cancelRect = Bounds(cancelBtn, dialog);
        var confirmRect = Bounds(confirmBtn, dialog);
        Check(footerRect.Inflate(1).Contains(cancelRect) && footerRect.Inflate(1).Contains(confirmRect)
            && cancelRect.Right + 4 <= confirmRect.Left
            && Math.Abs(cancelRect.Center.Y - confirmRect.Center.Y) <= 1,
            $"{scenario}: footer buttons misaligned cancel={cancelRect} confirm={confirmRect} footer={footerRect}");
        CheckButtonLabel(cancelBtn, scenario);
        CheckButtonLabel(confirmBtn, scenario);

        if (vm.HasRebootItems)
        {
            var rebootRect = Bounds(rebootHint, dialog);
            Check(rebootRect.Right + 4 <= cancelRect.Left,
                $"{scenario}: reboot hint overlaps CancelButton reboot={rebootRect} cancel={cancelRect}");
        }

        var rows = itemsCard.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Classes.Contains("confirm-row") && b.IsEffectivelyVisible)
            .ToList();
        Check(rows.Count == vm.Rows.Count,
            $"{scenario}: expected {vm.Rows.Count} rendered rows, found {rows.Count}");
        Check(scrollViewer.Bounds.Height <= 311,
            $"{scenario}: ScrollViewer exceeded MaxHeight ({scrollViewer.Bounds.Height:0.#})");

        var vBar = scrollViewer.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Vertical);
        var isScrollable = scrollViewer.Extent.Height > scrollViewer.Viewport.Height + 0.5;
        Check(scrollViewer.Classes.Contains("scrollable") == isScrollable,
            $"{scenario}: ScrollViewer.scrollable={scrollViewer.Classes.Contains("scrollable")}, expected={isScrollable}");
        if (vBar is not null && isScrollable)
        {
            var barRect = Bounds(vBar, dialog);
            foreach (var row in rows)
            {
                var sizeText = row.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Classes.Contains("confirm-row-size"));
                var sizeRect = Bounds(sizeText, dialog);
                Check(sizeRect.Right + 6 <= barRect.Left,
                    $"{scenario}: row size '{sizeText.Text}' overlaps/crowds scrollbar: size={sizeRect} bar={barRect}");
                CheckTextNotOverflowed(sizeText, dialog, scenario, $"rowSize:{sizeText.Text}");
            }
        }
    }

    internal static DiskSpaceMoveConfirmViewModel BuildScenarioViewModel(string scenario)
    {
        var driveD = new DriveOption(@"D:\", 512L * 1024 * 1024 * 1024, isSsd: true);
        var driveE = new DriveOption(@"E:\", 2L * 1024 * 1024 * 1024 * 1024, isSsd: false);

        return scenario switch
        {
            "single" => new DiskSpaceMoveConfirmViewModel(
            [
                (new ProbeRelocationItem(
                    "DownloadsRelocationName",
                    @"C:\Users\Demo\Downloads",
                    @"D:\UserProfile\Downloads",
                    @"C:\Users\Demo\Downloads",
                    18L * 1024 * 1024 * 1024), driveD),
            ]),
            "single_caution" => new DiskSpaceMoveConfirmViewModel(
            [
                (new ProbeRelocationItem(
                    "DockerMigrationName",
                    @"C:\Users\Demo\AppData\Local\Docker\wsl\disk",
                    @"D:\UserProfile\AppData\Local\Docker\wsl\disk",
                    @"C:\Users\Demo\AppData\Local\Docker\wsl\disk",
                    24L * 1024 * 1024 * 1024,
                    noticeKey: "DockerMigrationDescription",
                    targetHasContent: true), driveD),
            ]),
            "single_restore" => DiskSpaceMoveConfirmViewModel.ForRestore(
                new ProbeRelocationItem(
                    "DocumentsRelocationName",
                    @"D:\UserProfile\Documents",
                    @"E:\UserProfile\Documents",
                    @"C:\Users\Demo\Documents",
                    6L * 1024 * 1024 * 1024)),
            "batch_many" => new DiskSpaceMoveConfirmViewModel(
            [
                (new ProbeRelocationItem("DownloadsRelocationName", @"C:\Users\Demo\Downloads", @"D:\UserProfile\Downloads", @"C:\Users\Demo\Downloads", 12L * 1024 * 1024 * 1024), driveD),
                (new ProbeRelocationItem("VideosRelocationName", @"C:\Users\Demo\Videos", @"E:\UserProfile\Videos", @"C:\Users\Demo\Videos", 34L * 1024 * 1024 * 1024), driveE),
                (new ProbeRelocationItem("PicturesRelocationName", @"C:\Users\Demo\Pictures", @"D:\UserProfile\Pictures", @"C:\Users\Demo\Pictures", 8L * 1024 * 1024 * 1024), driveD),
                (new ProbeRelocationItem("DocumentsRelocationName", @"C:\Users\Demo\Documents", @"D:\UserProfile\Documents", @"C:\Users\Demo\Documents", 4L * 1024 * 1024 * 1024), driveD),
                (new ProbeRelocationItem("DesktopRelocationName", @"C:\Users\Demo\Desktop", @"D:\UserProfile\Desktop", @"C:\Users\Demo\Desktop", 2L * 1024 * 1024 * 1024), driveD),
                (new ProbeRelocationItem("MusicRelocationName", @"C:\Users\Demo\Music", @"E:\UserProfile\Music", @"C:\Users\Demo\Music", 1500L * 1024 * 1024), driveE),
                (new ProbeRelocationItem("DeveloperRelocationNuGetName", @"C:\Users\Demo\.nuget\packages", @"D:\UserProfile\.nuget\packages", @"C:\Users\Demo\.nuget\packages", 900L * 1024 * 1024), driveD),
                (new ProbeRelocationItem("DeveloperRelocationHuggingFaceName", @"C:\Users\Demo\.cache\huggingface", @"D:\UserProfile\.cache\huggingface", @"C:\Users\Demo\.cache\huggingface", 128L * 1024 * 1024), driveD),
            ]),
            "batch_caution" => new DiskSpaceMoveConfirmViewModel(
            [
                (new ProbeRelocationItem("DownloadsRelocationName", @"C:\Users\Demo\Downloads", @"D:\UserProfile\Downloads", @"C:\Users\Demo\Downloads", 14L * 1024 * 1024 * 1024), driveD),
                (new ProbeRelocationItem("DockerMigrationName", @"C:\Users\Demo\AppData\Local\Docker\wsl\disk", @"D:\UserProfile\AppData\Local\Docker\wsl\disk", @"C:\Users\Demo\AppData\Local\Docker\wsl\disk", 28L * 1024 * 1024 * 1024, noticeKey: "DockerMigrationDescription"), driveD),
                (new ProbeRelocationItem("DocumentsRelocationName", @"C:\Users\Demo\Documents", @"D:\UserProfile\Documents", @"C:\Users\Demo\Documents", 5L * 1024 * 1024 * 1024, targetHasContent: true), driveD),
                (new ProbeRelocationItem("PagingFileRelocationName", @"C:\pagefile.sys", @"D:\pagefile.sys", @"C:\pagefile.sys", 16L * 1024 * 1024 * 1024, requiresReboot: true), driveD),
                (new ProbeRelocationItem("VideosRelocationName", @"C:\Users\Demo\Videos", @"E:\UserProfile\Videos", @"C:\Users\Demo\Videos", 9L * 1024 * 1024 * 1024), driveE),
                (new ProbeRelocationItem("PicturesRelocationName", @"C:\Users\Demo\Pictures", @"D:\UserProfile\Pictures", @"C:\Users\Demo\Pictures", 3L * 1024 * 1024 * 1024), driveD),
            ]),
            _ => throw new ArgumentException($"Unknown move confirm dialog scenario: '{scenario}'"),
        };
    }

    public static async Task<(byte[] PngBytes, PixelSize PixelSize, string Summary)> RenderPreviewAsync(
        string scenario,
        string? themeArg,
        string? langArg)
    {
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;
        DiskSpaceMoveConfirmWindow? dialog = null;

        try
        {
            if (langArg is "zh" or "en")
                Localizer.Language = langArg;
            if (app is not null && themeArg is "dark" or "light")
                app.RequestedThemeVariant = themeArg == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;

            var dialogVm = BuildScenarioViewModel(scenario);
            dialog = new DiskSpaceMoveConfirmWindow(dialogVm)
            {
                ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            dialog.Show();
            await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);

            VerifyDialogLayout(dialog, $"preview:{scenario}:{langArg ?? savedLanguage}:{themeArg ?? savedTheme?.ToString()}");

            var scaling = dialog.RenderScaling;
            var pixelSize = new PixelSize(
                Math.Max(1, (int)Math.Ceiling(dialog.ClientSize.Width * scaling)),
                Math.Max(1, (int)Math.Ceiling(dialog.ClientSize.Height * scaling)));

            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(dialog);
            using var stream = new MemoryStream();
            bitmap.Save(stream, PngBitmapEncoderOptions.Default);

            var scroll = dialog.FindControl<ScrollViewer>("ItemsScrollViewer")!;
            var summary = $"scenario={scenario} lang={Localizer.Language} theme={dialog.ActualThemeVariant} "
                + $"client={dialog.ClientSize.Width:0}x{dialog.ClientSize.Height:0} px={pixelSize.Width}x{pixelSize.Height} "
                + $"rows={dialogVm.Rows.Count} caution={dialogVm.CautionCount} banner={dialogVm.ShowCautionBanner} "
                + $"reboot={dialogVm.HasRebootItems} restore={dialogVm.IsRestore} "
                + $"scrollExtent={scroll.Extent.Height:0.#}/{scroll.Viewport.Height:0.#} "
                + $"total={dialogVm.TotalSizeText} ({dialogVm.SummaryCaptionText})";
            return (stream.ToArray(), pixelSize, summary);
        }
        finally
        {
            dialog?.Close();
            if (app is not null && themeArg is "dark" or "light" && savedTheme is not null)
                app.RequestedThemeVariant = savedTheme;
            if (langArg is "zh" or "en")
                Localizer.Language = savedLanguage;
        }
    }

    public static async Task<string> RunAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        MainWindow window,
        MainViewModel vm)
    {
        if (vm.IsDiskSpaceActive)
            throw new InvalidOperationException("Wait until the current disk operation/scan finishes.");

        vm.EnsureDiskSpaceItems();
        using var status = vm.BeginProbe();
        var restoreLists = window.CaptureProbeListState(vm);
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;
        var savedTab = vm.SelectedTabIndex;
        var savedSearch = vm.SearchText;
        var savedAllGroups = vm.AllDiskSpaceGroups.ToList();
        var savedDisplayedGroups = vm.DiskSpaceGroups.ToList();
        var report = new StringBuilder();

        try
        {
            // 1. Verify ViewModel ordering, caution gating, restore/batch wording, and layout across scenarios, themes, and languages.
            var scenarios = new[] { "single", "single_caution", "single_restore", "batch_many", "batch_caution" };
            var checkedMatrix = 0;
            foreach (var lang in new[] { "zh", "en" })
            {
                Localizer.Language = lang;
                foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    if (app is not null)
                        app.RequestedThemeVariant = theme;
                    foreach (var scenario in scenarios)
                    {
                        var dialogVm = BuildScenarioViewModel(scenario);

                        if (scenario == "single")
                        {
                            Check(!dialogVm.IsRestore && !dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner
                                && dialogVm.IsConfirmDefault && !dialogVm.HasRebootItems
                                && dialogVm.TitleText == Localizer.Get("DiskSpaceMoveConfirmTitle")
                                && dialogVm.HeaderIconGlyph == "\uE8DE",
                                $"{lang}/{theme}/single flags");
                        }
                        else if (scenario == "single_caution")
                        {
                            Check(!dialogVm.IsRestore && dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner
                                && !dialogVm.IsConfirmDefault && dialogVm.HeaderIconGlyph == "\uE7BA"
                                && dialogVm.Rows.Single().HasNote
                                && dialogVm.Rows.Single().Note.Contains(Localizer.Get("DiskSpaceMoveTargetExistsNote").Trim(), StringComparison.Ordinal),
                                $"{lang}/{theme}/single_caution suppresses redundant banner and combines target-exists + move notice");
                        }
                        else if (scenario == "single_restore")
                        {
                            Check(dialogVm.IsRestore && !dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner
                                && dialogVm.IsConfirmDefault && dialogVm.HeaderIconGlyph == "\uE777"
                                && dialogVm.TitleText == Localizer.Get("DiskSpaceRestoreDefaultConfirmTitle")
                                && dialogVm.ConfirmButtonText == Localizer.Get("DiskSpaceRestoreConfirmStart"),
                                $"{lang}/{theme}/single_restore flags");
                        }
                        else if (scenario == "batch_many")
                        {
                            Check(!dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner && dialogVm.Rows.Count == 8
                                && dialogVm.TitleText == Localizer.Get("DiskSpaceBatchMoveConfirmTitle")
                                && dialogVm.Rows[0].Name == Localizer.Get("VideosRelocationName"),
                                $"{lang}/{theme}/batch_many sorts largest first and uses batch title");
                        }
                        else if (scenario == "batch_caution")
                        {
                            Check(dialogVm.HasCautionItems && dialogVm.CautionCount == 2 && dialogVm.ShowCautionBanner
                                && !dialogVm.IsConfirmDefault && dialogVm.HasRebootItems
                                && dialogVm.Rows.Take(2).All(r => r.RequiresCaution && r.HasNote)
                                && dialogVm.Rows.Skip(2).All(r => !r.RequiresCaution && !r.HasNote)
                                && dialogVm.Rows[0].Name == Localizer.Get("DockerMigrationName")
                                && dialogVm.Rows[1].Name == Localizer.Get("DocumentsRelocationName"),
                                $"{lang}/{theme}/batch_caution pins caution items at top sorted by size descending and shows reboot hint");
                        }

                        var dialog = new DiskSpaceMoveConfirmWindow(dialogVm)
                        {
                            ShowActivated = false,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        };
                        try
                        {
                            dialog.Show();
                            await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);
                            await Dispatcher.UIThread.InvokeAsync(dialog.UpdateLayout, DispatcherPriority.Background);
                            VerifyDialogLayout(dialog, $"{lang}/{theme}/{scenario}");

                            if (scenario is "batch_many" or "batch_caution")
                            {
                                var scroll = dialog.FindControl<ScrollViewer>("ItemsScrollViewer")!;
                                Check(scroll.Extent.Height > scroll.Viewport.Height,
                                    $"{lang}/{theme}/{scenario}: expected vertical scroll for {dialogVm.Rows.Count} rows");
                            }
                            checkedMatrix++;
                        }
                        finally
                        {
                            dialog.Close();
                        }
                    }
                }
            }

            // 2. Verify live modal flows (single move, batch move, restore default) using synthetic items only (zero disk I/O).
            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            var liveDrive = new DriveOption(systemRoot, 100L * 1024 * 1024 * 1024, isSsd: true);
            var synthSingle = new ProbeRelocationItem(
                "DownloadsRelocationName",
                @"Z:\SyntheticSource\Downloads",
                Path.Join(systemRoot, "SyntheticTarget", "Downloads"),
                Path.Join(systemRoot, "SyntheticDefault", "Downloads"),
                2048);
            var synthBatchA = new ProbeRelocationItem(
                "DocumentsRelocationName",
                @"Z:\SyntheticSource\Documents",
                Path.Join(systemRoot, "SyntheticTarget", "Documents"),
                Path.Join(systemRoot, "SyntheticDefault", "Documents"),
                4096,
                targetHasContent: true);
            var synthBatchB = new ProbeRelocationItem(
                "PicturesRelocationName",
                @"Z:\SyntheticSource\Pictures",
                Path.Join(systemRoot, "SyntheticTarget", "Pictures"),
                Path.Join(systemRoot, "SyntheticDefault", "Pictures"),
                1024);
            var synthRestore = new ProbeRelocationItem(
                "DesktopRelocationName",
                @"Z:\SyntheticRelocated\Desktop",
                Path.Join(systemRoot, "SyntheticTarget", "Desktop"),
                Path.Join(systemRoot, "SyntheticDefault", "Desktop"),
                2048);

            foreach (var item in new[] { synthSingle, synthBatchA, synthBatchB, synthRestore })
                item.SetTargetDrives([liveDrive]);
            synthBatchA.IsChecked = true;
            synthBatchB.IsChecked = true;

            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.Add(new DiskSpaceGroup(
                DiskSpaceRelocationItem.UserFolderRelocationGroup,
                [synthSingle, synthBatchA, synthBatchB, synthRestore]));
            vm.DiskRows.Replace(vm.AllDiskSpaceGroups, restoreExpansion: false);
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

            // 2a. Single move: Cancel then Confirm
            await ExerciseModalAsync(desktop, () => vm.MoveDiskSpaceItemCommand.ExecuteAsync(synthSingle),
                confirm: false, scenario: "live-single-cancel",
                assertDialog: d => Check(!d.ViewModel.IsRestore && d.ViewModel.Rows.Count == 1, "single move modal row count"));
            Check(synthSingle.MoveCalls == 0, "cancelling single move performs zero move");

            await ExerciseModalAsync(desktop, () => vm.MoveDiskSpaceItemCommand.ExecuteAsync(synthSingle),
                confirm: true, scenario: "live-single-confirm");
            Check(synthSingle.MoveCalls == 1 && synthSingle.State == DiskSpaceItemState.Done,
                "confirming single move enqueues and completes synthetic move");

            // 2b. Batch move: Cancel then Confirm
            await ExerciseModalAsync(desktop, () => vm.MoveCheckedDiskSpaceItemsCommand.ExecuteAsync(null),
                confirm: false, scenario: "live-batch-cancel",
                assertDialog: d => Check(d.ViewModel.Rows.Count == 2 && d.ViewModel.ShowCautionBanner, "batch move modal shows 2 rows and caution banner"));
            Check(synthBatchA.MoveCalls == 0 && synthBatchB.MoveCalls == 0, "cancelling batch move performs zero moves");

            await ExerciseModalAsync(desktop, () => vm.MoveCheckedDiskSpaceItemsCommand.ExecuteAsync(null),
                confirm: true, scenario: "live-batch-confirm");
            Check(synthBatchA.MoveCalls == 1 && synthBatchB.MoveCalls == 1
                && synthBatchA.State == DiskSpaceItemState.Done && synthBatchB.State == DiskSpaceItemState.Done,
                "confirming batch move enqueues and completes checked synthetic items");

            // 2c. Restore default: Cancel then Confirm
            await ExerciseModalAsync(desktop, () => vm.RestoreDiskSpaceItemDefaultCommand.ExecuteAsync(synthRestore),
                confirm: false, scenario: "live-restore-cancel",
                assertDialog: d => Check(d.ViewModel.IsRestore && d.ViewModel.Rows.Count == 1, "restore modal sets IsRestore"));
            Check(synthRestore.RestoreCalls == 0, "cancelling restore performs zero restore");

            await ExerciseModalAsync(desktop, () => vm.RestoreDiskSpaceItemDefaultCommand.ExecuteAsync(synthRestore),
                confirm: true, scenario: "live-restore-confirm");
            Check(synthRestore.RestoreCalls == 1 && synthRestore.State == DiskSpaceItemState.Done,
                "confirming restore enqueues and completes synthetic restore");

            report.Append($"PASS move_confirm_dialog: {checkedMatrix} layout/theme/language matrix checks (zh/en x dark/light x 5 scenarios), sorting & caution pinning, reboot & restore indicators, zero overflow/clipping, live modal Cancel & Confirm roundtrip (single/batch/restore)");
            return report.ToString();
        }
        finally
        {
            if (app is not null && savedTheme is not null)
                app.RequestedThemeVariant = savedTheme;
            Localizer.Language = savedLanguage;
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.AddRange(savedAllGroups);
            vm.DiskRows.Replace(savedDisplayedGroups, restoreExpansion: false);
            vm.SearchText = savedSearch;
            vm.SelectedTabIndex = savedTab;
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await restoreLists();
        }
    }

    private static async Task ExerciseModalAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        Func<Task> startCommand,
        bool confirm,
        string scenario,
        Action<DiskSpaceMoveConfirmWindow>? assertDialog = null)
    {
        var before = desktop.Windows.ToHashSet();
        var run = startCommand();
        await WaitForDialogAsync(desktop, before);
        var dialog = desktop.Windows.OfType<DiskSpaceMoveConfirmWindow>().Single(w => !before.Contains(w));
        try
        {
            VerifyDialogLayout(dialog, scenario);
            assertDialog?.Invoke(dialog);
            var button = dialog.FindControl<Button>(confirm ? "ConfirmButton" : "CancelButton")!;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            if (dialog.IsVisible)
                dialog.Close();
        }
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitForDialogAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        HashSet<Window> existing)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!desktop.Windows.OfType<DiskSpaceMoveConfirmWindow>().Any(w => !existing.Contains(w) && w.IsVisible))
        {
            if (Environment.TickCount64 > deadline)
                throw new InvalidOperationException("FAIL: DiskSpaceMoveConfirmWindow did not open in time");
            await Task.Delay(25);
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private sealed class ProbeRelocationItem : DiskSpaceRelocationItem
    {
        private readonly string _nameKey;
        private readonly string _targetPath;
        private readonly string _defaultLocation;
        private readonly string? _noticeKey;
        private readonly bool _targetHasContent;
        private readonly bool _requiresReboot;

        public int MoveCalls { get; private set; }
        public int RestoreCalls { get; private set; }

        public ProbeRelocationItem(
            string nameKey,
            string currentLocation,
            string targetPath,
            string defaultLocation,
            long? bytes,
            string? noticeKey = null,
            bool targetHasContent = false,
            bool requiresReboot = false)
        {
            _nameKey = nameKey;
            _targetPath = targetPath;
            _defaultLocation = defaultLocation;
            _noticeKey = noticeKey;
            _targetHasContent = targetHasContent;
            _requiresReboot = requiresReboot;
            CurrentLocation = currentLocation;
            SizeBytes = bytes;
            IsOnSystemDrive = DiskSpaceItemManager.IsOnSystemDrive(currentLocation);
            State = DiskSpaceItemState.Scanned;
            SetAvailable(true);
        }

        public override string NameKey => _nameKey;
        public override string DescriptionKey => _nameKey;
        public override string DefaultLocationText => _defaultLocation;
        public override bool IsAtDefaultLocation =>
            string.Equals(CurrentLocation, _defaultLocation, StringComparison.OrdinalIgnoreCase);
        public override bool RequiresReboot => _requiresReboot;
        public override string MoveNotice => _noticeKey is null ? "" : Localizer.Get(_noticeKey);
        protected override bool AllowSystemDriveTarget => true;

        public override string GetTargetPath(DriveOption drive) => _targetPath;
        public override bool TargetHasContent(DriveOption drive) => _targetHasContent;

        protected override Task RefreshCoreAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        protected override Task<(bool Succeeded, string? Error)> MoveCoreAsync(
            DriveOption drive,
            CancellationToken cancellationToken)
        {
            MoveCalls++;
            CurrentLocation = _targetPath;
            return Task.FromResult<(bool, string?)>((true, null));
        }

        protected override Task<(bool Succeeded, string? Error)> RestoreDefaultCoreAsync(
            CancellationToken cancellationToken)
        {
            RestoreCalls++;
            CurrentLocation = _defaultLocation;
            return Task.FromResult<(bool, string?)>((true, null));
        }
    }
}
