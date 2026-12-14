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

internal static class DiskSpaceCleanConfirmProbe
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

    private static void VerifyDialogLayout(DiskSpaceCleanConfirmWindow dialog, string scenario)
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
        var slowHint = dialog.FindControl<StackPanel>("SlowHintPanel")!;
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

        Check(slowHint.IsVisible == vm.HasSlowItems,
            $"{scenario}: SlowHintPanel visibility={slowHint.IsVisible}, expected={vm.HasSlowItems}");

        var cancelRect = Bounds(cancelBtn, dialog);
        var confirmRect = Bounds(confirmBtn, dialog);
        Check(footerRect.Inflate(1).Contains(cancelRect) && footerRect.Inflate(1).Contains(confirmRect)
            && cancelRect.Right + 4 <= confirmRect.Left
            && Math.Abs(cancelRect.Center.Y - confirmRect.Center.Y) <= 1,
            $"{scenario}: footer buttons misaligned cancel={cancelRect} confirm={confirmRect} footer={footerRect}");
        CheckButtonLabel(cancelBtn, scenario);
        CheckButtonLabel(confirmBtn, scenario);

        if (vm.HasSlowItems)
        {
            var slowRect = Bounds(slowHint, dialog);
            Check(slowRect.Right + 4 <= cancelRect.Left,
                $"{scenario}: slow hint overlaps CancelButton slow={slowRect} cancel={cancelRect}");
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

    internal static IReadOnlyList<DiskSpaceCleanupItem> BuildScenarioItems(string scenario, MainViewModel vm)
    {
        if (scenario == "current_checked")
        {
            vm.EnsureDiskSpaceItems();
            var checkedItems = vm.DiskSpaceCleanupItems
                .Where(item => item.IsChecked && item.ReclaimableBytes > 0)
                .ToList();
            if (checkedItems.Count > 0)
                return checkedItems;
        }

        return scenario switch
        {
            "single" =>
            [
                new ProbeCleanupItem("TempFilesCleanupName", 440L * 1024 * 1024),
            ],
            "single_caution" =>
            [
                new ProbeCleanupItem("OldDriversCleanupName", 3_435_973_837L,
                    caution: true, noteKey: "OldDriversConfirmNote"),
            ],
            "routine_many" =>
            [
                new ProbeCleanupItem("TempFilesCleanupName", 1_986_422_374L),
                new ProbeCleanupItem("WindowsUpdateCacheCleanupName", 1_127_428_915L),
                new ProbeCleanupItem("EdgeCacheCleanupName", 684_195_840L),
                new ProbeCleanupItem("ChromeCacheCleanupName", 542_113_792L),
                new ProbeCleanupItem("PnpmStoreCleanupName", 2_254_857_830L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup, upperBound: true),
                new ProbeCleanupItem("DeveloperCargoCleanupName", 412_090_368L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("AppElectronAiEditorsCleanupName", 386_924_544L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("DeveloperVsCodeCleanupName", 274_726_912L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("AiToolCodexStandaloneCleanupName", 248_512_512L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("AiToolT3CodeCleanupName", 192_937_984L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("NuGetHttpCacheCleanupName", 163_577_856L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("RecycleBinCleanupName", 118_489_088L),
                new ProbeCleanupItem("WindowsLogsCleanupName", 89_128_960L),
                new ProbeCleanupItem("ElectronUpdaterCleanupName", 64_172_800L),
                new ProbeCleanupItem("DeveloperPackageManagersCleanupName", 38_797_312L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
            ],
            _ => // "mixed_caution"
            [
                new ProbeCleanupItem("TempFilesCleanupName", 1_850_000_000L),
                new ProbeCleanupItem("EdgeCacheCleanupName", 612_000_000L),
                new ProbeCleanupItem("PnpmStoreCleanupName", 1_450_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup, upperBound: true),
                new ProbeCleanupItem("DeveloperCargoCleanupName", 380_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("AppElectronAiEditorsCleanupName", 320_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("DeveloperVsCodeCleanupName", 215_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("RecycleBinCleanupName", 145_000_000L),
                new ProbeCleanupItem("WindowsLogsCleanupName", 95_000_000L),
                new ProbeCleanupItem("AiToolT3CodeCleanupName", 178_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup),
                new ProbeCleanupItem("PreviousInstallationCleanupName", 19_756_849_562L,
                    caution: true, slow: true, noteProvider: () => string.Format(Localizer.Get("PreviousInstallationRollbackAvailable"), 6)),
                new ProbeCleanupItem("ShadowCopiesCleanupName", 4_831_838_208L,
                    caution: true, upperBound: true, noteKey: "ShadowCopiesConfirmNote"),
                new ProbeCleanupItem("DeveloperMavenCleanupName", 924_000_000L,
                    groupKey: DeveloperCacheCleanupItem.DeveloperGroup, caution: true, noteKey: "DeveloperMavenConfirmNote"),
            ],
        };
    }

    public static async Task<(byte[] PngBytes, PixelSize Size, string Summary)> RenderPreviewAsync(
        MainViewModel vm,
        string scenario,
        string? themeArg,
        string? langArg)
    {
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;
        DiskSpaceCleanConfirmWindow? dialog = null;

        try
        {
            if (langArg is "zh" or "en")
                Localizer.Language = langArg;
            if (app is not null && themeArg is "dark" or "light")
                app.RequestedThemeVariant = themeArg == "light" ? ThemeVariant.Light : ThemeVariant.Dark;

            var items = BuildScenarioItems(scenario, vm);
            var dialogVm = new DiskSpaceCleanConfirmViewModel(items);
            dialog = new DiskSpaceCleanConfirmWindow(dialogVm)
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
                + $"slow={dialogVm.HasSlowItems} scrollExtent={scroll.Extent.Height:0.#}/{scroll.Viewport.Height:0.#} "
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
            // 1. Verify ViewModel ordering, caution gating, upper-bound wording, and layout across scenarios, themes, and languages.
            var scenarios = new[] { "single", "single_caution", "routine_many", "mixed_caution" };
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
                        var items = BuildScenarioItems(scenario, vm);
                        var dialogVm = new DiskSpaceCleanConfirmViewModel(items);

                        if (scenario == "single")
                        {
                            Check(!dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner && dialogVm.IsConfirmDefault && !dialogVm.HasSlowItems,
                                $"{lang}/{theme}/single flags");
                        }
                        else if (scenario == "single_caution")
                        {
                            Check(dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner && !dialogVm.IsConfirmDefault && dialogVm.Rows.Single().HasNote,
                                $"{lang}/{theme}/single_caution suppresses redundant banner and keeps note");
                        }
                        else if (scenario == "routine_many")
                        {
                            Check(!dialogVm.HasCautionItems && !dialogVm.ShowCautionBanner && dialogVm.Rows.Count == 15
                                && dialogVm.Rows.All(r => !r.HasNote),
                                $"{lang}/{theme}/routine_many omits noisy developer description walls");
                            // Largest item (pnpm 2.1 GB) must come first and carry upper-bound prefix.
                            var upToPrefix = string.Format(Localizer.Get("DiskSpaceUpToSize"), "").Trim();
                            Check(dialogVm.Rows[0].Name == Localizer.Get("PnpmStoreCleanupName")
                                && dialogVm.Rows[0].SizeText.Contains(upToPrefix, StringComparison.Ordinal),
                                $"{lang}/{theme}/routine_many sorts largest first and marks upper bound");
                        }
                        else if (scenario == "mixed_caution")
                        {
                            Check(dialogVm.HasCautionItems && dialogVm.CautionCount == 3 && dialogVm.ShowCautionBanner
                                && !dialogVm.IsConfirmDefault && dialogVm.HasSlowItems,
                                $"{lang}/{theme}/mixed_caution flags");
                            Check(dialogVm.Rows.Take(3).All(r => r.RequiresCaution && r.HasNote)
                                && dialogVm.Rows.Skip(3).All(r => !r.RequiresCaution && !r.HasNote),
                                $"{lang}/{theme}/mixed_caution pins all 3 caution items at top");
                            Check(dialogVm.Rows[0].Name == Localizer.Get("PreviousInstallationCleanupName")
                                && dialogVm.Rows[1].Name == Localizer.Get("ShadowCopiesCleanupName")
                                && dialogVm.Rows[2].Name == Localizer.Get("DeveloperMavenCleanupName"),
                                $"{lang}/{theme}/mixed_caution sorts caution items by size descending");
                        }

                        var dialog = new DiskSpaceCleanConfirmWindow(dialogVm)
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

                            if (scenario is "routine_many" or "mixed_caution")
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

            // 2. Verify real CleanCheckedDiskSpaceItemsCommand modal flow (Cancel then Confirm) using synthetic items only.
            var synthA = new ProbeCleanupItem("TempFilesCleanupName", 2048);
            var synthB = new ProbeCleanupItem("OldDriversCleanupName", 4096, caution: true, noteKey: "OldDriversConfirmNote");
            synthA.IsChecked = true;
            synthB.IsChecked = true;

            vm.SearchText = "";
            vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            vm.AllDiskSpaceGroups.Clear();
            vm.AllDiskSpaceGroups.Add(new DiskSpaceGroup("DiskSpaceCleanup", [synthA, synthB]));
            vm.DiskRows.Replace(vm.AllDiskSpaceGroups, restoreExpansion: false);
            vm.NotifyDiskSpaceTestSummaryRefresh();
            await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

            Check(vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null), "CleanChecked enabled before modal check");

            // 2a. Cancel path
            var beforeCancel = desktop.Windows.ToHashSet();
            var cancelRun = vm.CleanCheckedDiskSpaceItemsCommand.ExecuteAsync(null);
            await WaitForDialogAsync(desktop, beforeCancel);
            var cancelDialog = desktop.Windows.OfType<DiskSpaceCleanConfirmWindow>().Single(w => !beforeCancel.Contains(w));
            try
            {
                Check(vm.IsDiskSpaceCleaning && !vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null),
                    "CleanChecked disabled while confirmation dialog is open");
                VerifyDialogLayout(cancelDialog, "live-cancel");
                var cancelBtn = cancelDialog.FindControl<Button>("CancelButton")!;
                cancelBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                if (cancelDialog.IsVisible)
                    cancelDialog.Close();
            }
            await cancelRun.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!vm.IsDiskSpaceCleaning && vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null)
                && synthA.CleanCalls == 0 && synthB.CleanCalls == 0,
                "cancelling dialog re-enables CleanChecked and performs zero cleanup");

            // 2b. Confirm path
            var beforeConfirm = desktop.Windows.ToHashSet();
            var confirmRun = vm.CleanCheckedDiskSpaceItemsCommand.ExecuteAsync(null);
            await WaitForDialogAsync(desktop, beforeConfirm);
            var confirmDialog = desktop.Windows.OfType<DiskSpaceCleanConfirmWindow>().Single(w => !beforeConfirm.Contains(w));
            try
            {
                var confirmBtn = confirmDialog.FindControl<Button>("ConfirmButton")!;
                confirmBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally
            {
                if (confirmDialog.IsVisible)
                    confirmDialog.Close();
            }
            await confirmRun.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!vm.IsDiskSpaceCleaning && synthA.CleanCalls == 1 && synthB.CleanCalls == 1
                && synthA.State == DiskSpaceItemState.Done && synthB.State == DiskSpaceItemState.Done,
                "confirming dialog enqueues and cleans checked synthetic items");

            report.Append($"PASS confirm_dialog: {checkedMatrix} layout/theme/language matrix checks (zh/en x dark/light x 4 scenarios), sorting & caution pinning, upper-bound & slow indicators, zero overflow/clipping, live modal Cancel & Confirm roundtrip");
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

    private static async Task WaitForDialogAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        HashSet<Window> existing)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!desktop.Windows.OfType<DiskSpaceCleanConfirmWindow>().Any(w => !existing.Contains(w) && w.IsVisible))
        {
            if (Environment.TickCount64 > deadline)
                throw new InvalidOperationException("FAIL: DiskSpaceCleanConfirmWindow did not open in time");
            await Task.Delay(25);
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private sealed class ProbeCleanupItem : DiskSpaceCleanupItem
    {
        private readonly string _nameKey;
        private readonly string _groupKey;
        private readonly bool _caution;
        private readonly bool _slow;
        private readonly bool _upperBound;
        private readonly string? _noteKey;
        private readonly Func<string>? _noteProvider;
        private long _remaining;

        public int CleanCalls { get; private set; }

        public ProbeCleanupItem(
            string nameKey,
            long bytes,
            string groupKey = "DiskSpaceCleanup",
            bool caution = false,
            bool slow = false,
            bool upperBound = false,
            string? noteKey = null,
            Func<string>? noteProvider = null)
            : base(initialChecked: true)
        {
            _nameKey = nameKey;
            _groupKey = groupKey;
            _caution = caution;
            _slow = slow;
            _upperBound = upperBound;
            _noteKey = noteKey;
            _noteProvider = noteProvider;
            _remaining = bytes;
            SizeBytes = bytes;
            State = DiskSpaceItemState.Scanned;
        }

        public override string GroupNameKey => _groupKey;
        public override string NameKey => _nameKey;
        public override string DescriptionKey => "TempFilesCleanupDescription";
        public override bool RequiresCaution => _caution;
        public override bool IsSlow => _slow;
        public override bool IsReclaimableUpperBound => _upperBound;
        public override string? CleanupConfirmNote =>
            _noteProvider?.Invoke() ?? (_noteKey is not null ? Localizer.Get(_noteKey) : null);

        protected override Task<long> ScanCore(CancellationToken cancellationToken) =>
            Task.FromResult(_remaining);

        protected override Task<bool> CleanCore(CancellationToken cancellationToken)
        {
            CleanCalls++;
            _remaining = 0;
            return Task.FromResult(true);
        }
    }
}
