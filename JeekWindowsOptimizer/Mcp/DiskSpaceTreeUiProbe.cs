using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class DiskSpaceTreeUiProbe
{
    private static void Check(bool condition, string message) =>
        DiskSpaceCleanupProbe.Require(condition, message);

    private static Rect Bounds(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    private static void CheckButtonLabel(Button button, string scenario)
    {
        var text = button.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.IsEffectivelyVisible);
        if (text is null)
            return;
        var label = Bounds(text, button);
        var box = new Rect(button.Bounds.Size);
        Check(
            box.Inflate(0.8).Contains(label)
            && text.TextLayout.Width <= label.Width + 1.5
            && text.TextLayout.Height <= label.Height + 1.5
            && !text.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
            $"{scenario}: button '{button.Name ?? text.Text}' clipped: label={label} box={box}");
    }

    internal static (DiskTreeNode Root, List<RelocatedDirectorySummary> Relocated, List<DriveOption> Drives) BuildSyntheticTree(int extraDirs = 320)
    {
        var sysRoot = DiskSpaceItemManager.SystemDriveRoot;
        var userProfile = DirectoryJunction.NormalizeDisplayPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var userName = Path.GetFileName(userProfile);
        if (string.IsNullOrWhiteSpace(userName))
            userName = "User";

        var root = new DiskTreeNode(sysRoot, sysRoot, isDirectory: true, parent: null)
        {
            ChildrenLoaded = true,
            DirectFilesLoaded = true,
        };

        DiskTreeNode AddDir(DiskTreeNode parent, string name, long directBytes = 0, int directFiles = 0, bool accessDenied = false, bool isRelocated = false, string? reparseTarget = null)
        {
            var fullPath = parent.FullPath.EndsWith('\\')
                ? parent.FullPath + name
                : parent.FullPath + "\\" + name;
            var node = new DiskTreeNode(name, fullPath, isDirectory: true, parent)
            {
                DirectFileBytes = directBytes,
                DirectFileCount = directFiles,
                IsAccessDenied = accessDenied,
                IsReparsePoint = isRelocated,
                ReparseTag = isRelocated ? DirectoryJunction.IoReparseTagMountPoint : 0u,
                ReparseTarget = reparseTarget,
                ReparseTargetResolved = true,
                IsRelocatedJunction = isRelocated,
                IsManagedRelocation = isRelocated,
                ChildrenLoaded = true,
                DirectFilesLoaded = true,
            };
            parent.Children.Add(node);
            return node;
        }

        void AddFile(DiskTreeNode parent, string name, long size)
        {
            var fullPath = parent.FullPath.EndsWith('\\')
                ? parent.FullPath + name
                : parent.FullPath + "\\" + name;
            var f = new DiskTreeNode(name, fullPath, isDirectory: false, parent)
            {
                SizeBytes = size,
                ChildrenLoaded = true,
                DirectFilesLoaded = true,
            };
            parent.DirectFiles.Add(f);
            parent.DirectFileBytes += size;
            parent.DirectFileCount++;
        }

        // Root direct files (pagefile + hiberfil + large dump)
        AddFile(root, "pagefile.sys", 8L * 1024 * 1024 * 1024);
        AddFile(root, "hiberfil.sys", 6L * 1024 * 1024 * 1024);
        AddFile(root, "big-root-archive.iso", 2_400_000_000L);
        root.SortDirectFilesBySize();

        // Top-level system & user folders
        var users = AddDir(root, "Users");
        var me = AddDir(users, userName);
        var downloads = AddDir(me, "Downloads");
        AddFile(downloads, "Windows11_24H2.iso", 5_800_000_000L);
        AddFile(downloads, "SDK_Installer.exe", 920_000_000L);
        AddFile(downloads, "notes.txt", 4096);
        downloads.SortDirectFilesBySize();

        var appData = AddDir(me, "AppData");
        var localApp = AddDir(appData, "Local");
        var dockerDir = AddDir(localApp, "Docker");
        AddFile(dockerDir, "ext4.vhdx", 18_500_000_000L);
        var cargoDir = AddDir(me, ".cargo");
        AddFile(cargoDir, "registry-cache.dat", 3_200_000_000L);

        var windows = AddDir(root, "Windows", directBytes: 24_000_000_000L, directFiles: 45_000);
        var programFiles = AddDir(root, "Program Files");
        var adobe = AddDir(programFiles, "Adobe Studio", directBytes: 12_400_000_000L, directFiles: 8_420);
        _ = adobe;
        var programData = AddDir(root, "ProgramData", directBytes: 6_200_000_000L, directFiles: 12_300, accessDenied: true);
        _ = programData;

        var games = AddDir(root, "Games");
        AddDir(games, "Cyberpunk2077", isRelocated: true, reparseTarget: @"D:\Games\Cyberpunk2077");
        AddDir(games, "BaldursGate3", isRelocated: true, reparseTarget: @"E:\Games\BaldursGate3");
        AddFile(games, "shader-pack.pak", 4_600_000_000L);
        games.SortDirectFilesBySize();

        var logs = AddDir(root, "Logs", directBytes: 120L * 1024 * 1024, directFiles: 64);
        _ = logs;

        var workspace = AddDir(root, "Projects");
        for (var i = 0; i < extraDirs; i++)
        {
            var bytes = i < 40 ? (long)(600 - i * 10) * 1024 * 1024 : (long)(500 + i) * 1024;
            AddDir(workspace, $"Repo_{i:D3}", directBytes: bytes, directFiles: 12 + (i % 40));
        }

        // Bottom-up aggregate
        static void Aggregate(DiskTreeNode node)
        {
            if (node.IsReparsePoint)
            {
                node.SizeBytes = 0;
                node.SubtreeFileCount = 0;
                node.SubtreeDirCount = 0;
                return;
            }
            long total = node.DirectFileBytes;
            int files = node.DirectFileCount;
            int dirs = 0;
            foreach (var c in node.Children)
            {
                Aggregate(c);
                total += c.SizeBytes;
                files += c.SubtreeFileCount;
                dirs += c.SubtreeDirCount + 1;
            }
            node.SizeBytes = total;
            node.SubtreeFileCount = files;
            node.SubtreeDirCount = dirs;
            node.SortChildrenBySize();
        }
        Aggregate(root);

        var relocated = new List<RelocatedDirectorySummary>
        {
            new(Path.Join(sysRoot, @"Games\Cyberpunk2077"), @"D:\Games\Cyberpunk2077", true, true, true, 72_400_000_000L, DateTimeOffset.UtcNow.AddDays(-5)),
            new(Path.Join(sysRoot, @"Games\BaldursGate3"), @"E:\Games\BaldursGate3", true, true, true, 148_000_000_000L, DateTimeOffset.UtcNow.AddDays(-2)),
        };

        var drives = new List<DriveOption>
        {
            new(@"D:\", 420L * 1024 * 1024 * 1024, true),
            new(@"E:\", 1_200L * 1024 * 1024 * 1024, false),
        };

        return (root, relocated, drives);
    }

    private static (DiskTreeOperationPlan Plan, List<DriveOption> Drives) BuildDialogScenario(string target)
    {
        var drives = new List<DriveOption>
        {
            new(@"D:\", 420L * 1024 * 1024 * 1024, true),
            new(@"E:\", 1_200L * 1024 * 1024 * 1024, false),
        };

        DiskPathGuardResult MakeGuard(string path, DiskPathTier tier, string code, string reason,
            IReadOnlyList<LockingProcessInfo>? procs = null,
            IReadOnlyList<RegisteredServiceMatch>? svcs = null) =>
            new(path, tier, code, string.IsNullOrEmpty(reason) ? [] : [reason], procs ?? [], svcs ?? []);

        return target switch
        {
            "relocate_standard" => (
                new DiskTreeOperationPlan(
                    @"C:\Games\Starfield",
                    DiskPathAction.Relocate,
                    CanProceed: true,
                    MakeGuard(@"C:\Games\Starfield", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Games\Starfield", @"D:\Games\Starfield", RelocationRouteKind.DirectoryJunction, null, null, true, false, false, null),
                    @"D:\Games\Starfield",
                    118L * 1024 * 1024 * 1024,
                    420L * 1024 * 1024 * 1024,
                    false,
                    null,
                    []
                ), drives),

            "relocate_high_risk" => (
                new DiskTreeOperationPlan(
                    @"C:\Program Files\Adobe Studio",
                    DiskPathAction.Relocate,
                    CanProceed: true,
                    MakeGuard(
                        @"C:\Program Files\Adobe Studio",
                        DiskPathTier.Tier1HighRisk,
                        "ProgramFilesSubdirectory",
                        "Directory is inside Program Files.",
                        procs:
                        [
                            new LockingProcessInfo(14820, "AdobeStudio", "Adobe Creative Studio", @"C:\Program Files\Adobe Studio\AdobeStudio.exe", "ProcessExecutable", null),
                            new LockingProcessInfo(9216, "CrashHandler", "Adobe Crash Handler", @"C:\Program Files\Adobe Studio\CrashHandler.exe", "RestartManager", @"C:\Program Files\Adobe Studio\session.lock"),
                        ],
                        svcs:
                        [
                            new RegisteredServiceMatch("AdobeUpdateSvc", "Adobe Studio Update Service", @"C:\Program Files\Adobe Studio\UpdateSvc.exe", IsRunning: true),
                        ]
                    ),
                    new RelocationRouteInfo(@"C:\Program Files\Adobe Studio", @"D:\Program Files\Adobe Studio", RelocationRouteKind.DirectoryJunction, null, null, true, false, false, null),
                    @"D:\Program Files\Adobe Studio",
                    12_400_000_000L,
                    420L * 1024 * 1024 * 1024,
                    false,
                    null,
                    []
                ), drives),

            "relocate_user_folder" => (
                new DiskTreeOperationPlan(
                    @"C:\Users\User\Downloads",
                    DiskPathAction.Relocate,
                    CanProceed: true,
                    MakeGuard(@"C:\Users\User\Downloads", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Users\User\Downloads", @"D:\UserProfile\Downloads", RelocationRouteKind.UserFolderShellRedirect, "DownloadsRelocationName", "Downloads", false, true, false, null),
                    @"D:\UserProfile\Downloads",
                    6_720_000_000L,
                    420L * 1024 * 1024 * 1024,
                    false,
                    null,
                    []
                ), drives),

            "relocate_wsl" => (
                new DiskTreeOperationPlan(
                    @"C:\Users\User\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu\LocalState",
                    DiskPathAction.Relocate,
                    CanProceed: false,
                    MakeGuard(@"C:\Users\User\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu\LocalState", DiskPathTier.Tier1HighRisk, "AppDataSubdirectory", "Inside AppData."),
                    new RelocationRouteInfo(@"C:\Users\User\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu\LocalState", @"D:\UserProfile\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu\LocalState", RelocationRouteKind.DedicatedWsl, "WslRelocation:Ubuntu-24.04", "Ubuntu-24.04", false, true, false, null),
                    @"D:\UserProfile\AppData\Local\Packages\CanonicalGroupLimited.Ubuntu\LocalState",
                    24_500_000_000L,
                    420L * 1024 * 1024 * 1024,
                    false,
                    null,
                    ["WSL distribution 'Ubuntu-24.04' must use the dedicated WSL migrator (Junction fallback is disabled)."]
                ), drives),

            "relocate_dedicated" => (
                new DiskTreeOperationPlan(
                    @"C:\Users\User\.gradle",
                    DiskPathAction.Relocate,
                    CanProceed: true,
                    MakeGuard(@"C:\Users\User\.gradle", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Users\User\.gradle", @"D:\UserProfile\.gradle", RelocationRouteKind.DedicatedDeveloperCache, "DeveloperRelocationGradleName", "Gradle", true, true, false, null),
                    @"D:\UserProfile\.gradle",
                    3_200_000_000L,
                    420L * 1024 * 1024 * 1024,
                    false,
                    null,
                    []
                ), drives),

            "relocate_restore" => (
                new DiskTreeOperationPlan(
                    @"C:\Games\Cyberpunk2077",
                    DiskPathAction.Restore,
                    CanProceed: true,
                    MakeGuard(@"C:\Games\Cyberpunk2077", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Games\Cyberpunk2077", @"C:\Games\Cyberpunk2077", RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"D:\Games\Cyberpunk2077"),
                    @"C:\Games\Cyberpunk2077",
                    72_400_000_000L,
                    180L * 1024 * 1024 * 1024,
                    true,
                    @"D:\Games\Cyberpunk2077",
                    []
                ), drives),

            "relocate_retarget" => (
                new DiskTreeOperationPlan(
                    @"C:\Games\Cyberpunk2077",
                    DiskPathAction.Relocate,
                    CanProceed: true,
                    MakeGuard(@"C:\Games\Cyberpunk2077", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Games\Cyberpunk2077", @"E:\Games\Cyberpunk2077", RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"D:\Games\Cyberpunk2077"),
                    @"E:\Games\Cyberpunk2077",
                    72_400_000_000L,
                    1_200L * 1024 * 1024 * 1024,
                    true,
                    @"D:\Games\Cyberpunk2077",
                    []
                ), [drives[1]]),

            "delete_dir" => (
                new DiskTreeOperationPlan(
                    @"C:\Projects\OldBuildArtifacts",
                    DiskPathAction.Delete,
                    CanProceed: true,
                    MakeGuard(@"C:\Projects\OldBuildArtifacts", DiskPathTier.Tier1HighRisk, "NonEmptyPermanentDelete", "Non-empty folder permanent delete."),
                    new RelocationRouteInfo(@"C:\Projects\OldBuildArtifacts", null, RelocationRouteKind.DirectoryJunction, null, null, true, false, false, null),
                    null,
                    4_850_000_000L,
                    0,
                    false,
                    null,
                    []
                ), drives),

            "delete_high_risk" => (
                new DiskTreeOperationPlan(
                    @"C:\ProgramData\TelemetryCache",
                    DiskPathAction.Delete,
                    CanProceed: true,
                    MakeGuard(
                        @"C:\ProgramData\TelemetryCache",
                        DiskPathTier.Tier1HighRisk,
                        "ProgramDataSubdirectory",
                        "Directory is inside ProgramData.",
                        procs:
                        [
                            new LockingProcessInfo(6412, "DiagAgent", "Diagnostics Collector", @"C:\ProgramData\TelemetryCache\DiagAgent.exe", "RestartManager", @"C:\ProgramData\TelemetryCache\data.db"),
                        ],
                        svcs:
                        [
                            new RegisteredServiceMatch("DiagCollectSvc", "Diagnostics Collector Service", @"C:\ProgramData\TelemetryCache\DiagAgent.exe", IsRunning: true),
                        ]
                    ),
                    new RelocationRouteInfo(@"C:\ProgramData\TelemetryCache", null, RelocationRouteKind.DirectoryJunction, null, null, true, false, false, null),
                    null,
                    2_150_000_000L,
                    0,
                    false,
                    null,
                    []
                ), drives),

            _ => ( // "delete_junction" or "delete_junction_target"
                new DiskTreeOperationPlan(
                    @"C:\Games\Cyberpunk2077",
                    DiskPathAction.DeleteLinkOnly,
                    CanProceed: true,
                    MakeGuard(@"C:\Games\Cyberpunk2077", DiskPathTier.Tier2Standard, "Standard", ""),
                    new RelocationRouteInfo(@"C:\Games\Cyberpunk2077", null, RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"D:\Games\Cyberpunk2077"),
                    null,
                    0,
                    0,
                    true,
                    @"D:\Games\Cyberpunk2077",
                    []
                ), drives),
        };
    }

    private static void VerifyRelocateDialogLayout(DiskTreeRelocateConfirmWindow dialog, string scenario)
    {
        var winRect = new Rect(dialog.ClientSize);
        Check(winRect.Width is >= 480 and <= 640 && winRect.Height is >= 220 and <= 682,
            $"{scenario}: unexpected relocate dialog size {winRect}");

        var header = dialog.FindControl<Grid>("DialogHeader")!;
        var footer = dialog.FindControl<Border>("DialogFooter")!;
        var cancelBtn = dialog.FindControl<Button>("CancelButton")!;
        var confirmBtn = dialog.FindControl<Button>("ConfirmButton")!;
        var headerRect = Bounds(header, dialog);
        var footerRect = Bounds(footer, dialog);
        Check(winRect.Inflate(1).Contains(headerRect) && winRect.Inflate(1).Contains(footerRect),
            $"{scenario}: header/footer outside bounds");
        var cancelRect = Bounds(cancelBtn, dialog);
        var confirmRect = Bounds(confirmBtn, dialog);
        Check(cancelRect.Right + 4 <= confirmRect.Left && Math.Abs(cancelRect.Center.Y - confirmRect.Center.Y) <= 1,
            $"{scenario}: footer buttons misaligned cancel={cancelRect} confirm={confirmRect}");
        CheckButtonLabel(cancelBtn, scenario);
        CheckButtonLabel(confirmBtn, scenario);
    }

    private static void VerifyDeleteDialogLayout(DiskTreeDeleteConfirmWindow dialog, string scenario)
    {
        var winRect = new Rect(dialog.ClientSize);
        Check(winRect.Width is >= 470 and <= 640 && winRect.Height is >= 220 and <= 682,
            $"{scenario}: unexpected delete dialog size {winRect}");

        var header = dialog.FindControl<Grid>("DialogHeader")!;
        var footer = dialog.FindControl<Border>("DialogFooter")!;
        var cancelBtn = dialog.FindControl<Button>("CancelButton")!;
        var confirmBtn = dialog.FindControl<Button>("ConfirmButton")!;
        var headerRect = Bounds(header, dialog);
        var footerRect = Bounds(footer, dialog);
        Check(winRect.Inflate(1).Contains(headerRect) && winRect.Inflate(1).Contains(footerRect),
            $"{scenario}: header/footer outside bounds");
        var cancelRect = Bounds(cancelBtn, dialog);
        var confirmRect = Bounds(confirmBtn, dialog);
        Check(cancelRect.Right + 4 <= confirmRect.Left && Math.Abs(cancelRect.Center.Y - confirmRect.Center.Y) <= 1,
            $"{scenario}: footer buttons misaligned cancel={cancelRect} confirm={confirmRect}");
        CheckButtonLabel(cancelBtn, scenario);
        CheckButtonLabel(confirmBtn, scenario);
    }

    public static async Task<string> RunAsync(MainWindow liveWindow, MainViewModel liveVm)
    {
        using var liveProbeScope = liveVm.BeginProbe();
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLang = Localizer.Language;
        var savedTab = liveVm.SelectedTabIndex;
        var savedSubView = liveVm.DiskSpaceSubView;
        var report = new StringBuilder();

        // Part 1: Isolated offscreen window with synthetic 320+ node tree to test virtualization, interaction, & layout.
        using var probeVm = new MainViewModel(probe: true) { IsBusy = false };
        var probeWindow = new MainWindow(probe: true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Position = new PixelPoint(-30000, -30000),
            ShowInTaskbar = false,
            ShowActivated = false,
            DataContext = probeVm,
        };

        async Task LayoutProbeAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);
        }

        try
        {
            var (root, relocated, drives) = BuildSyntheticTree(320);
            probeVm.EnsureDiskSpaceItems();
            probeVm.DiskTreeIndex.LoadSyntheticForProbe(root, 500L * 1024 * 1024 * 1024, 180L * 1024 * 1024 * 1024, relocated);
            probeVm.EnsureDiskTreeQuickJumps();
            probeVm.DiskTreeFlattener.ResetExpansion(root.FullPath);
            probeVm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            probeVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
            probeVm.RefreshDiskTreeTargetDrives(drives);
            probeVm.RefreshDiskTreeRelocatedEntries();
            probeVm.RefreshDiskTreeRows();
            Check(probeVm.DiskTreeTargetDrives.Count == drives.Count
                && probeVm.DiskTreeTargetDrives[0].Root.Equals(drives[0].Root, StringComparison.OrdinalIgnoreCase),
                "synthetic target drives preserved after switching to Tree sub-view");

            probeWindow.Show();
            await LayoutProbeAsync();

            var itemsControl = probeWindow.FindControl<ItemsControl>("DiskTreeItemsControl")!;
            var treeHeader = probeWindow.FindControl<Border>("DiskTreeTableHeader")!;

            // Expand Projects (320 children) and verify virtualization container count stays bounded.
            var projectsPath = Path.Join(root.FullPath, "Projects");
            Check(probeVm.NavigateToDiskTreePathCore(projectsPath, expandTarget: true), "navigate to Projects");
            await LayoutProbeAsync();

            Check(itemsControl.ItemsPanelRoot is VirtualizingStackPanel, "DiskTreeItemsControl uses VirtualizingStackPanel");
            var totalRows = itemsControl.Items.Count;
            var realized = itemsControl.GetRealizedContainers().Count();
            Check(totalRows >= 320 && realized > 0 && realized < totalRows / 3,
                $"tree virtualization failed: total={totalRows}, realized={realized}");

            // Collapse and re-expand Projects
            var projectsRow = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, projectsPath, StringComparison.OrdinalIgnoreCase));
            Check(projectsRow.IsExpanded, "Projects initially expanded");
            await probeVm.ToggleDiskTreeRowAsync(projectsRow);
            await LayoutProbeAsync();
            Check(itemsControl.Items.Count < 30, $"collapse Projects left {itemsControl.Items.Count} rows");

            // Expand <Files> bucket on root
            var bucketRow = probeVm.DiskTreeRows.First(r => r.IsBucketRow && string.Equals(r.FullPath, root.FullPath, StringComparison.OrdinalIgnoreCase));
            await probeVm.ToggleDiskTreeRowAsync(bucketRow);
            await LayoutProbeAsync();
            var pagefileRow = probeVm.DiskTreeRows.FirstOrDefault(r => r.IsFileRow && r.DisplayName.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase));
            var isoRow = probeVm.DiskTreeRows.FirstOrDefault(r => r.IsFileRow && r.DisplayName.Equals("big-root-archive.iso", StringComparison.OrdinalIgnoreCase));
            Check(pagefileRow is not null && !pagefileRow.CanDelete && pagefileRow.IsProtected && !pagefileRow.ShowRelocateButton,
                "pagefile.sys must be Tier 0 protected file with Delete disabled and no Relocate");
            Check(isoRow is not null && isoRow.CanDelete && !isoRow.ShowRelocateButton,
                "normal file supports Delete and hides Relocate");

            // Quick jump to AppData & Breadcrumbs
            var appDataPath = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData");
            Check(probeVm.NavigateToDiskTreePathCore(appDataPath, expandTarget: true), "Quick jump to AppData");
            await LayoutProbeAsync();
            Check(probeVm.DiskTreeBreadcrumbs.Count >= 3 && probeVm.DiskTreeBreadcrumbs[^1].Label.Equals("AppData", StringComparison.OrdinalIgnoreCase),
                $"unexpected breadcrumbs: {string.Join("/", probeVm.DiskTreeBreadcrumbs.Select(b => b.Label))}");

            // Hide <10 MB filter keeps relocated junctions visible
            Check(probeVm.NavigateToDiskTreePathCore(projectsPath, expandTarget: true), "re-expand Projects for filter test");
            var beforeFilter = probeVm.DiskTreeRows.Count;
            probeVm.HideSmallDiskTreeItems = true;
            await LayoutProbeAsync();
            var afterFilter = probeVm.DiskTreeRows.Count;
            Check(afterFilter < beforeFilter && afterFilter > 30, $"Hide <10 MB filter: {beforeFilter} -> {afterFilter}");
            probeVm.HideSmallDiskTreeItems = false;

            // Search filter linked with SearchText
            probeVm.SearchText = "Cyberpunk2077";
            await LayoutProbeAsync();
            Check(probeVm.DiskTreeRows.Any(r => r.DisplayName.Equals("Cyberpunk2077", StringComparison.OrdinalIgnoreCase) && r.IsRelocatedJunction),
                "Search found relocated Cyberpunk2077");
            probeVm.SearchText = "";
            await LayoutProbeAsync();

            // Keyboard navigation (Down / Right / Left / Up)
            probeVm.SelectedDiskTreeRow = probeVm.DiskTreeRows[0];
            Check(await probeVm.HandleDiskTreeKeyNavigationAsync("Down"), "keyboard Down");
            Check(probeVm.SelectedDiskTreeRow == probeVm.DiskTreeRows[1], "keyboard Down moved selection");
            Check(await probeVm.HandleDiskTreeKeyNavigationAsync("Up"), "keyboard Up");
            Check(probeVm.SelectedDiskTreeRow == probeVm.DiskTreeRows[0], "keyboard Up moved selection back");

            // Responsive layout checks at 920px, 1220px & 1400px across zh/en x dark/light,
            // with Games expanded so relocated rows (Restore + Move + Delete + More) are verified for clipping & scrollbar overlap.
            var treePanel = probeWindow.FindControl<Border>("DiskTreePanel")!;
            var treeScrollViewer = probeWindow.FindControl<ScrollViewer>("DiskTreeScrollViewer")!;
            var gamesPath = Path.Join(root.FullPath, "Games");
            probeVm.DiskTreeFlattener.ResetExpansion(root.FullPath);
            probeVm.DiskTreeFlattener.SetDirExpanded(gamesPath, true);
            probeVm.RefreshDiskTreeRows();
            probeWindow.ScrollDiskTreeRowIntoView(0);
            await LayoutProbeAsync();

            var layoutMatrixCount = 0;
            foreach (var width in new[] { 920, 1220, 1400 })
            foreach (var lang in new[] { "zh", "en" })
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                probeWindow.Width = width;
                Localizer.Language = lang;
                if (app is not null)
                    app.RequestedThemeVariant = theme;
                probeVm.RefreshDiskTreeRows();
                await LayoutProbeAsync();

                var scenario = $"{width}/{lang}/{theme}";
                var countCol = treeHeader.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains("tree-col-count"));
                var expectCountVisible = width >= 1150;
                Check(countCol.IsEffectivelyVisible == expectCountVisible,
                    $"{scenario}: tree-col-count visible={countCol.IsEffectivelyVisible}, expected={expectCountVisible}");

                var headerRect = Bounds(treeHeader, probeWindow);
                Check(headerRect.Width > 500 && headerRect.Right <= probeWindow.ClientSize.Width + 1,
                    $"{scenario}: header bounds={headerRect} window={probeWindow.ClientSize}");

                Border HeaderCol(string cls) => treeHeader.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Classes.Contains(cls));
                var headerShareRect = Bounds(HeaderCol("tree-col-share"), probeWindow);
                var headerSizeRect = Bounds(HeaderCol("tree-col-size"), probeWindow);
                var headerStatusRect = Bounds(HeaderCol("tree-col-status"), probeWindow);
                var headerActionsRect = Bounds(HeaderCol("tree-col-actions"), probeWindow);
                Rect? headerCountRect = expectCountVisible ? Bounds(countCol, probeWindow) : null;

                var panelRect = Bounds(treePanel, probeWindow);
                var vBar = treeScrollViewer.GetVisualDescendants().OfType<ScrollBar>()
                    .FirstOrDefault(sb => sb.Orientation == Orientation.Vertical && sb.IsEffectivelyVisible);
                Rect? vBarRect = vBar is not null ? Bounds(vBar, probeWindow) : null;

                var minExpectedShareBarWidth = width >= 1150 ? 132.0 : 74.0;
                var relocatedRowsChecked = 0;
                var smallShareRowsChecked = 0;
                var zeroShareRowsChecked = 0;
                foreach (var container in itemsControl.GetRealizedContainers())
                {
                    if (!container.IsEffectivelyVisible)
                        continue;
                    var rowBorder = container.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(b => b.Classes.Contains("tree-row") && b.IsEffectivelyVisible);
                    if (rowBorder?.DataContext is not DiskTreeRow row)
                        continue;

                    // Verify header/row column alignment & prominent share bar geometry
                    Border? RowCol(string cls) => rowBorder.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(b => b.Classes.Contains(cls) && b.IsEffectivelyVisible);

                    var shareBorder = RowCol("tree-col-share");
                    var sizeBorder = RowCol("tree-col-size");
                    var statusBorder = RowCol("tree-col-status");
                    var actionsBorder = RowCol("tree-col-actions");
                    if (shareBorder is null || sizeBorder is null || statusBorder is null || actionsBorder is null)
                        continue;

                    void CheckAligned(string colName, Rect rowColRect, Rect hdrColRect)
                    {
                        Check(Math.Abs(rowColRect.Left - hdrColRect.Left) <= 1.0 && Math.Abs(rowColRect.Right - hdrColRect.Right) <= 1.0,
                            $"{scenario}/{row.DisplayName}: {colName} misaligned row={rowColRect} header={hdrColRect}");
                    }

                    var shareRect = Bounds(shareBorder, probeWindow);
                    var sizeRect = Bounds(sizeBorder, probeWindow);
                    var statusRect = Bounds(statusBorder, probeWindow);
                    var actionsRect = Bounds(actionsBorder, probeWindow);
                    CheckAligned("tree-col-share", shareRect, headerShareRect);
                    CheckAligned("tree-col-size", sizeRect, headerSizeRect);
                    CheckAligned("tree-col-status", statusRect, headerStatusRect);
                    CheckAligned("tree-col-actions", actionsRect, headerActionsRect);
                    if (headerCountRect is { } hdrCount)
                    {
                        var rowCountCol = RowCol("tree-col-count");
                        Check(rowCountCol is not null, $"{scenario}/{row.DisplayName}: missing visible tree-col-count");
                        CheckAligned("tree-col-count", Bounds(rowCountCol!, probeWindow), hdrCount);
                    }

                    var shareBar = shareBorder.GetVisualDescendants().OfType<ProgressBar>()
                        .FirstOrDefault(p => p.Classes.Contains("tree-share-bar") && p.IsEffectivelyVisible);
                    Check(shareBar is not null, $"{scenario}/{row.DisplayName}: missing tree-share-bar");
                    var shareBarRect = Bounds(shareBar!, probeWindow);
                    Check(shareBarRect.Height >= 14.5 && shareBarRect.Width >= minExpectedShareBarWidth,
                        $"{scenario}/{row.DisplayName}: share bar too small size={shareBarRect.Size} (minW={minExpectedShareBarWidth}, minH=14.5)");

                    var sharePctText = shareBorder.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(t => t.Classes.Contains("tree-share-pct") && t.IsEffectivelyVisible);
                    Check(sharePctText is not null, $"{scenario}/{row.DisplayName}: missing tree-share-pct");
                    if (sharePctText is null)
                        continue;
                    var sharePctRect = Bounds(sharePctText, probeWindow);
                    Check(shareBarRect.Right + 4 <= sharePctRect.Left
                        && sharePctText.TextLayout.Width <= sharePctRect.Width + 1.5
                        && !sharePctText.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
                        $"{scenario}/{row.DisplayName}: share percent clipped or overlapping bar={shareBarRect} pct={sharePctRect} text='{sharePctText.Text}'");

                    var indicator = shareBar!.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(b => b.Name == "PART_Indicator");
                    Check(indicator is not null, $"{scenario}/{row.DisplayName}: missing PART_Indicator in share bar template");
                    if (row.IsZeroShare)
                    {
                        zeroShareRowsChecked++;
                        Check(!indicator!.IsEffectivelyVisible,
                            $"{scenario}/{row.DisplayName}: zero-share row should hide PART_Indicator");
                    }
                    else
                    {
                        Check(indicator!.IsEffectivelyVisible && indicator.Bounds.Width >= 3.5 && indicator.Bounds.Height >= 12.0,
                            $"{scenario}/{row.DisplayName}: non-zero share indicator too small bounds={indicator.Bounds} share={row.ShareOfParentPercent:0.###}%");
                        if (row.ShareOfParentPercent < 2.0)
                            smallShareRowsChecked++;
                    }

                    Check(actionsRect.Right <= panelRect.Right + 0.5,
                        $"{scenario}/{row.DisplayName}: actions column overflows panel actions={actionsRect} panel={panelRect}");
                    if (vBarRect is { } bar)
                    {
                        Check(actionsRect.Right <= bar.Left + 0.5,
                            $"{scenario}/{row.DisplayName}: actions column overlaps scrollbar actions={actionsRect} scrollbar={bar}");
                    }

                    var visibleButtons = actionsBorder.GetVisualDescendants().OfType<Button>()
                        .Where(b => b.IsEffectivelyVisible)
                        .Select(b => (Button: b, Rect: Bounds(b, probeWindow)))
                        .OrderBy(x => x.Rect.Left)
                        .ToList();

                    if (row.IsRelocatedJunction)
                    {
                        relocatedRowsChecked++;
                        Check(visibleButtons.Count == 4
                            && visibleButtons.Any(x => x.Button.Classes.Contains("tree-action-more")),
                            $"{scenario}/{row.DisplayName}: expected 4 visible buttons including '...' on relocated row, got {visibleButtons.Count}");
                    }

                    for (var i = 0; i < visibleButtons.Count; i++)
                    {
                        var (btn, btnRect) = visibleButtons[i];
                        Check(btnRect.Width >= 20 && btnRect.Height >= 20,
                            $"{scenario}/{row.DisplayName}: button collapsed size={btnRect}");
                        Check(btnRect.Left >= actionsRect.Left - 0.5 && btnRect.Right <= actionsRect.Right + 0.5,
                            $"{scenario}/{row.DisplayName}: action button '{btn.Content ?? "..."}' overflows actions column btn={btnRect} col={actionsRect}");
                        Check(btnRect.Right <= panelRect.Right + 0.5,
                            $"{scenario}/{row.DisplayName}: action button overflows tree panel btn={btnRect} panel={panelRect}");
                        if (vBarRect is { } scrollBarRect)
                        {
                            Check(btnRect.Right <= scrollBarRect.Left + 0.5,
                                $"{scenario}/{row.DisplayName}: action button overlaps scrollbar btn={btnRect} scrollbar={scrollBarRect}");
                        }
                        if (i > 0)
                        {
                            var prevRect = visibleButtons[i - 1].Rect;
                            Check(prevRect.Right <= btnRect.Left + 0.5,
                                $"{scenario}/{row.DisplayName}: adjacent action buttons overlap prev={prevRect} cur={btnRect}");
                        }
                        CheckButtonLabel(btn, $"{scenario}/{row.DisplayName}");
                    }
                }

                Check(relocatedRowsChecked >= 2,
                    $"{scenario}: expected >= 2 realized relocated rows checked, got {relocatedRowsChecked}");
                Check(zeroShareRowsChecked >= 2,
                    $"{scenario}: expected >= 2 zero-share rows checked, got {zeroShareRowsChecked}");
                Check(smallShareRowsChecked >= 1,
                    $"{scenario}: expected >= 1 small-share (<2%) row checked for min-width visibility, got {smallShareRowsChecked}");
                layoutMatrixCount++;
            }

            // Verify temporary status scope restores previous status cleanly.
            probeVm.SetStatus("DiskTreeScanCancelledStatus");
            var beforeTempStatus = probeVm.StatusMessage;
            using (probeVm.BeginTemporaryStatus("DiskTreePlanningOperation"))
            {
                Check(probeVm.StatusMessage != beforeTempStatus, "temporary planning status applied");
            }
            Check(probeVm.StatusMessage == beforeTempStatus, "temporary planning status restored after dispose");

            // Part 2: Relocate & Delete Confirm Dialogs across zh/en x dark/light
            var dialogChecks = 0;
            var relocateTargets = new[] { "relocate_standard", "relocate_high_risk", "relocate_user_folder", "relocate_wsl", "relocate_dedicated", "relocate_restore", "relocate_retarget" };
            var deleteTargets = new[] { "delete_dir", "delete_high_risk", "delete_junction" };

            foreach (var lang in new[] { "zh", "en" })
            {
                Localizer.Language = lang;
                foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
                {
                    if (app is not null)
                        app.RequestedThemeVariant = theme;

                    foreach (var target in relocateTargets)
                    {
                        var (plan, scenarioDrives) = BuildDialogScenario(target);
                        var dlgVm = new DiskTreeRelocateConfirmViewModel(plan, scenarioDrives, driveRoot =>
                            plan with
                            {
                                ResolvedTargetPath = Path.Join(driveRoot, @"Games\Starfield"),
                                AvailableBytes = scenarioDrives.First(d => d.Root == driveRoot).FreeBytes,
                            });

                        if (target == "relocate_standard")
                        {
                            Check(dlgVm.CanConfirm && dlgVm.IsConfirmDefault, $"{lang}/{theme}/relocate_standard default");
                            dlgVm.SelectedDrive = scenarioDrives[1];
                            Check(dlgVm.MappedTargetPath.StartsWith(@"E:\", StringComparison.OrdinalIgnoreCase),
                                $"{lang}/{theme}/relocate_standard live drive switch updated mapped path");
                        }
                        else if (target == "relocate_high_risk")
                        {
                            Check(dlgVm.IsHighRisk && dlgVm.HasLockEntries && !dlgVm.IsConfirmDefault,
                                $"{lang}/{theme}/relocate_high_risk flags");
                        }
                        else if (target == "relocate_wsl")
                        {
                            Check(dlgVm.IsWslBlocked && !dlgVm.CanConfirm && dlgVm.ShowJumpToDedicatedButton,
                                $"{lang}/{theme}/relocate_wsl blocks Junction and shows native jump");
                        }
                        else if (target == "relocate_dedicated")
                        {
                            Check(dlgVm.IsDedicatedWithFallback && !dlgVm.CanConfirm && dlgVm.ShowJumpToDedicatedButton,
                                $"{lang}/{theme}/relocate_dedicated requires explicit Junction opt-in");
                            dlgVm.AllowJunctionFallbackChecked = true;
                            Check(dlgVm.CanConfirm, $"{lang}/{theme}/relocate_dedicated enables confirm after opt-in");
                        }

                        if (target == "relocate_standard" && theme == ThemeVariant.Dark)
                        {
                            // Verify insufficient-space deduplication and localized validation errors.
                            var lowSpacePlan = plan with
                            {
                                CanProceed = false,
                                AvailableBytes = 10L * 1024 * 1024 * 1024,
                                ValidationErrors =
                                [
                                    "Insufficient space on target drive: required 118 GB, available 10 GB.",
                                ],
                            };
                            var lowSpaceVm = new DiskTreeRelocateConfirmViewModel(lowSpacePlan, scenarioDrives);
                            Check(lowSpaceVm.HasSpaceWarning && !lowSpaceVm.HasValidationError && !lowSpaceVm.CanConfirm,
                                $"{lang}/low_space: expected localized SpaceWarning without duplicate ValidationError");

                            var nonEmptyPlan = plan with
                            {
                                CanProceed = false,
                                ValidationErrors =
                                [
                                    @"Target directory already exists and is not empty: D:\Games\Starfield",
                                ],
                            };
                            var nonEmptyVm = new DiskTreeRelocateConfirmViewModel(nonEmptyPlan, scenarioDrives);
                            Check(nonEmptyVm.HasValidationError && !nonEmptyVm.CanConfirm,
                                $"{lang}/non_empty: validation error displayed");
                            if (lang == "zh")
                            {
                                Check(nonEmptyVm.ValidationErrorText.Contains("目标目录已存在且非空", StringComparison.Ordinal),
                                    $"zh/non_empty: expected localized validation error, got '{nonEmptyVm.ValidationErrorText}'");
                            }
                        }

                        var dlg = new DiskTreeRelocateConfirmWindow(dlgVm)
                        {
                            ShowActivated = false,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        };
                        try
                        {
                            dlg.Show();
                            await Dispatcher.UIThread.InvokeAsync(dlg.UpdateLayout, DispatcherPriority.Background);
                            await Dispatcher.UIThread.InvokeAsync(dlg.UpdateLayout, DispatcherPriority.Background);
                            VerifyRelocateDialogLayout(dlg, $"{lang}/{theme}/{target}");
                            dialogChecks++;
                        }
                        finally { dlg.Close(); }
                    }

                    foreach (var target in deleteTargets)
                    {
                        var (plan, _) = BuildDialogScenario(target);
                        var dlgVm = new DiskTreeDeleteConfirmViewModel(plan, isDirectory: true, fileCount: 420, dirCount: 38, junctionTargetBytes: 72_400_000_000L);

                        Check(!dlgVm.IsConfirmDefault, $"{lang}/{theme}/{target}: permanent delete is never default");
                        if (target == "delete_junction")
                        {
                            Check(dlgVm.IsSourceJunction && dlgVm.IsDeleteLinkOnly && dlgVm.SelectedJunctionDeleteMode == JunctionDeleteMode.LinkOnly,
                                $"{lang}/{theme}/delete_junction defaults to LinkOnly");
                            dlgVm.IsDeleteLinkAndTarget = true;
                            Check(!dlgVm.IsDeleteLinkOnly && dlgVm.SelectedJunctionDeleteMode == JunctionDeleteMode.LinkAndTarget && dlgVm.IsHighRisk,
                                $"{lang}/{theme}/delete_junction toggles cleanly to LinkAndTarget");
                            dlgVm.IsDeleteLinkOnly = true;
                        }

                        var dlg = new DiskTreeDeleteConfirmWindow(dlgVm)
                        {
                            ShowActivated = false,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen,
                        };
                        try
                        {
                            dlg.Show();
                            await Dispatcher.UIThread.InvokeAsync(dlg.UpdateLayout, DispatcherPriority.Background);
                            await Dispatcher.UIThread.InvokeAsync(dlg.UpdateLayout, DispatcherPriority.Background);
                            VerifyDeleteDialogLayout(dlg, $"{lang}/{theme}/{target}");
                            dialogChecks++;
                        }
                        finally { dlg.Close(); }
                    }
                }
            }

            // Part 3: Live MainWindow sub-view toggle check (and restore in finally)
            liveVm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
            liveVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
            await Dispatcher.UIThread.InvokeAsync(liveWindow.UpdateLayout, DispatcherPriority.Background);
            var liveTreePanel = liveWindow.FindControl<Border>("DiskTreePanel")!;
            var liveCleanupScroll = liveWindow.FindControl<ScrollViewer>("DiskSpaceContentScrollViewer")!;
            Check(liveTreePanel.IsEffectivelyVisible && !liveCleanupScroll.IsEffectivelyVisible,
                "live MainWindow switched cleanly to Space Analysis sub-view");

            report.Append(
                $"PASS disk_space_tree_ui_probe: virtualized={realized}/{totalRows} rows, "
                + $"expand/collapse + <Files> lazy bucket + QuickJump + Breadcrumbs + Hide<10MB + Search + KeyboardNav verified, "
                + $"{layoutMatrixCount} responsive tree layouts (920/1220/1400 x zh/en x dark/light with relocated action-button geometry), "
                + $"{dialogChecks} relocate/delete confirm dialog layouts verified, live sub-view switch verified.");
            return report.ToString();
        }
        finally
        {
            probeWindow.DataContext = null;
            probeWindow.Close();
            if (app is not null && savedTheme is not null)
                app.RequestedThemeVariant = savedTheme;
            Localizer.Language = savedLang;
            liveVm.DiskSpaceSubView = savedSubView;
            liveVm.SelectedTabIndex = savedTab;
            await Dispatcher.UIThread.InvokeAsync(liveWindow.UpdateLayout, DispatcherPriority.Background);
        }
    }

    public static async Task<(byte[] PngBytes, PixelSize Size, string Summary)> RenderPreviewAsync(
        MainWindow window,
        MainViewModel vm,
        string target,
        string? themeArg,
        string? langArg,
        double? widthArg,
        bool expandFiles,
        bool useSynthetic
    )
    {
        var app = Application.Current;
        var savedTheme = app?.RequestedThemeVariant;
        var savedLanguage = Localizer.Language;

        if (target == "tree_view")
        {
            if (useSynthetic)
            {
                MainViewModel? synthVm = null;
                MainWindow? synthWin = null;
                try
                {
                    if (langArg is "zh" or "en")
                        Localizer.Language = langArg;
                    if (app is not null && themeArg is "dark" or "light")
                        app.RequestedThemeVariant = themeArg == "light" ? ThemeVariant.Light : ThemeVariant.Dark;

                    synthVm = new MainViewModel(probe: true) { IsBusy = false };
                    synthWin = new MainWindow(probe: true)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Position = new PixelPoint(-30000, -30000),
                        ShowInTaskbar = false,
                        ShowActivated = false,
                        Width = widthArg is >= 920 and <= 2400 ? widthArg.Value : 1220,
                        Height = 860,
                        DataContext = synthVm,
                    };

                    var (root, relocated, drives) = BuildSyntheticTree(80);
                    synthVm.EnsureDiskSpaceItems();
                    synthVm.DiskTreeIndex.LoadSyntheticForProbe(root, 500L * 1024 * 1024 * 1024, 155L * 1024 * 1024 * 1024, relocated);
                    synthVm.EnsureDiskTreeQuickJumps();
                    synthVm.DiskTreeFlattener.ResetExpansion(root.FullPath);
                    synthVm.DiskTreeFlattener.SetDirExpanded(Path.Join(root.FullPath, "Games"), true);
                    if (expandFiles)
                        synthVm.DiskTreeFlattener.SetBucketExpanded(root.FullPath, true);
                    synthVm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
                    synthVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
                    synthVm.RefreshDiskTreeTargetDrives(drives);
                    synthVm.RefreshDiskTreeRelocatedEntries();
                    synthVm.RefreshDiskTreeRows();

                    synthWin.Show();
                    await Dispatcher.UIThread.InvokeAsync(synthWin.UpdateLayout, DispatcherPriority.Background);
                    await Dispatcher.UIThread.InvokeAsync(synthWin.UpdateLayout, DispatcherPriority.Background);

                    var (png, px) = RenderWindowToPng(synthWin);
                    return (png, px, $"target=tree_view(synthetic) lang={Localizer.Language} theme={synthWin.ActualThemeVariant} client={synthWin.ClientSize.Width:0}x{synthWin.ClientSize.Height:0} rows={synthVm.DiskTreeRows.Count} expandFiles={expandFiles}");
                }
                finally
                {
                    if (synthWin is not null)
                    {
                        synthWin.DataContext = null;
                        synthWin.Close();
                    }
                    synthVm?.Dispose();
                    if (app is not null && themeArg is "dark" or "light" && savedTheme is not null)
                        app.RequestedThemeVariant = savedTheme;
                    if (langArg is "zh" or "en")
                        Localizer.Language = savedLanguage;
                }
            }

            // Live tree view capture (restores all user state in finally)
            var savedWidth = window.Width;
            var savedTab = vm.SelectedTabIndex;
            var savedSubView = vm.DiskSpaceSubView;
            var savedSearch = vm.SearchText;
            var restoreLists = window.CaptureProbeListState(vm);
            var hadExpandedBucket = vm.DiskTreeIndex.HasIndex && vm.DiskTreeFlattener.IsBucketExpanded(vm.DiskTreeIndex.RootPath);

            try
            {
                if (langArg is "zh" or "en")
                    Localizer.Language = langArg;
                if (app is not null && themeArg is "dark" or "light")
                    app.RequestedThemeVariant = themeArg == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                if (widthArg is >= 920 and <= 2400)
                    window.Width = widthArg.Value;

                vm.SearchText = "";
                vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
                vm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
                if (!vm.DiskTreeIndex.HasIndex)
                    await vm.ScanDiskTreeAsync();

                if (expandFiles && vm.DiskTreeIndex.Root is { DirectFileCount: > 0 } liveRoot)
                {
                    await Task.Run(() => vm.DiskTreeIndex.GetChildren(liveRoot.FullPath, includeDirectFiles: true));
                    vm.DiskTreeFlattener.SetBucketExpanded(liveRoot.FullPath, true);
                }

                vm.RefreshDiskTreeRelocatedEntries();
                vm.RefreshDiskTreeRows();
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);

                var (png, px) = RenderWindowToPng(window);
                return (png, px, $"target=tree_view(live) lang={Localizer.Language} theme={window.ActualThemeVariant} client={window.ClientSize.Width:0}x{window.ClientSize.Height:0} rows={vm.DiskTreeRows.Count} expandFiles={expandFiles}");
            }
            finally
            {
                if (expandFiles && !hadExpandedBucket && vm.DiskTreeIndex.HasIndex)
                    vm.DiskTreeFlattener.SetBucketExpanded(vm.DiskTreeIndex.RootPath, false);
                if (app is not null && themeArg is "dark" or "light" && savedTheme is not null)
                    app.RequestedThemeVariant = savedTheme;
                if (langArg is "zh" or "en")
                    Localizer.Language = savedLanguage;
                if (widthArg is >= 920 and <= 2400)
                    window.Width = savedWidth;
                vm.SearchText = savedSearch;
                vm.DiskSpaceSubView = savedSubView;
                vm.SelectedTabIndex = savedTab;
                if (vm.DiskTreeIndex.HasIndex)
                    vm.RefreshDiskTreeRows();
                await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
                await restoreLists();
            }
        }

        // Confirmation dialog preview (zero side effects)
        Window? dialog = null;
        try
        {
            if (langArg is "zh" or "en")
                Localizer.Language = langArg;
            if (app is not null && themeArg is "dark" or "light")
                app.RequestedThemeVariant = themeArg == "light" ? ThemeVariant.Light : ThemeVariant.Dark;

            var (plan, drives) = BuildDialogScenario(target);
            if (target.StartsWith("delete_", StringComparison.Ordinal))
            {
                var dlgVm = new DiskTreeDeleteConfirmViewModel(plan, isDirectory: true, fileCount: 1_248, dirCount: 64, junctionTargetBytes: 72_400_000_000L);
                if (target == "delete_junction_target")
                    dlgVm.IsDeleteLinkAndTarget = true;
                var delWin = new DiskTreeDeleteConfirmWindow(dlgVm)
                {
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                dialog = delWin;
                delWin.Show();
                await Dispatcher.UIThread.InvokeAsync(delWin.UpdateLayout, DispatcherPriority.Background);
                await Dispatcher.UIThread.InvokeAsync(delWin.UpdateLayout, DispatcherPriority.Background);
                VerifyDeleteDialogLayout(delWin, $"preview:{target}");
                var (png, px) = RenderWindowToPng(delWin);
                return (png, px, $"target={target} lang={Localizer.Language} theme={delWin.ActualThemeVariant} client={delWin.ClientSize.Width:0}x{delWin.ClientSize.Height:0} mode={dlgVm.SelectedJunctionDeleteMode} highRisk={dlgVm.IsHighRisk}");
            }
            else
            {
                var dlgVm = new DiskTreeRelocateConfirmViewModel(plan, drives);
                var relocWin = new DiskTreeRelocateConfirmWindow(dlgVm)
                {
                    ShowActivated = false,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                dialog = relocWin;
                relocWin.Show();
                await Dispatcher.UIThread.InvokeAsync(relocWin.UpdateLayout, DispatcherPriority.Background);
                await Dispatcher.UIThread.InvokeAsync(relocWin.UpdateLayout, DispatcherPriority.Background);
                VerifyRelocateDialogLayout(relocWin, $"preview:{target}");
                var (png, px) = RenderWindowToPng(relocWin);
                return (png, px, $"target={target} lang={Localizer.Language} theme={relocWin.ActualThemeVariant} client={relocWin.ClientSize.Width:0}x{relocWin.ClientSize.Height:0} canConfirm={dlgVm.CanConfirm} highRisk={dlgVm.IsHighRisk}");
            }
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

    private static (byte[] PngBytes, PixelSize Size) RenderWindowToPng(Window window)
    {
        var scaling = window.RenderScaling;
        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scaling)),
            Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scaling)));
        using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scaling, 96 * scaling));
        bitmap.Render(window);
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return (stream.ToArray(), pixelSize);
    }
}
