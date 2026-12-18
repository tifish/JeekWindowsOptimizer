using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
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
        var gradleDir = AddDir(me, ".gradle");
        AddFile(gradleDir, "caches.bin", 2_800_000_000L);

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
        LocalizationProbe.CheckVisibleText(dialog, scenario);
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
        LocalizationProbe.CheckVisibleText(dialog, scenario);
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

            // Context menu & shared '...' menu checks (zh/en, all row kinds, safe jump actions, sidebar relocated menu)
            var contextMenuChecks = await VerifyContextMenusAsync(probeWindow, probeVm, root, LayoutProbeAsync);

            // Responsive layout checks at 920px, 1220px & 1400px across zh/en x dark/light,
            // with Games expanded so relocated rows (Restore + Move + Delete + More) are verified for clipping & scrollbar overlap.
            var treePanel = probeWindow.FindControl<Border>("DiskTreePanel")!;
            var treeScrollViewer = probeWindow.FindControl<ScrollViewer>("DiskTreeScrollViewer")!;
            var gamesPath = Path.Join(root.FullPath, "Games");
            probeVm.DiskTreeFlattener.ResetExpansion(root.FullPath);
            probeVm.DiskTreeFlattener.SetDirExpanded(gamesPath, true);
            probeVm.RefreshDiskTreeRows();
            probeVm.SelectedDiskTreeRow = null;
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
                var vBar = CheckScrollBar(treeScrollViewer, Orientation.Vertical, scenario);
                var vBarRect = Bounds(vBar, probeWindow);

                var minExpectedShareBarWidth = width >= 1150 ? 132.0 : 74.0;
                var relocatedRowsChecked = 0;
                var smallShareRowsChecked = 0;
                var zeroShareRowsChecked = 0;
                var primaryTextColor = probeWindow.TryFindResource("PrimaryTextBrush", theme, out var primaryRes)
                    && primaryRes is ISolidColorBrush primaryBrush
                    ? primaryBrush.Color
                    : (Color?)null;
                var successTintColor = probeWindow.TryFindResource("SuccessTintBrush", theme, out var successTintRes)
                    && successTintRes is ISolidColorBrush successTintBrush
                    ? successTintBrush.Color
                    : (Color?)null;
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
                        Check(rowBorder.Classes.Contains("relocated"),
                            $"{scenario}/{row.DisplayName}: relocated row missing 'relocated' class");
                        var rowNameText = rowBorder.GetVisualDescendants().OfType<TextBlock>()
                            .FirstOrDefault(t => t.Classes.Contains("tree-name") && t.IsEffectivelyVisible);
                        Check(rowNameText is not null, $"{scenario}/{row.DisplayName}: missing tree-name text");
                        if (primaryTextColor is { } primaryFg && rowNameText is not null)
                        {
                            var nameFg = (rowNameText.Foreground as ISolidColorBrush)?.Color;
                            Check(nameFg != primaryFg,
                                $"{scenario}/{row.DisplayName}: relocated row name foreground ({nameFg}) should recede from primary ({primaryFg})");
                        }
                        Check(shareBar!.Opacity < 0.8,
                            $"{scenario}/{row.DisplayName}: relocated zero-share bar track should soften (opacity={shareBar.Opacity:0.##})");
                        var statusPill = statusBorder.GetVisualDescendants().OfType<Border>()
                            .FirstOrDefault(b => b.Classes.Contains("tree-status-pill") && b.IsEffectivelyVisible);
                        Check(statusPill is not null, $"{scenario}/{row.DisplayName}: missing visible relocated status pill");
                        if (successTintColor is { } satSuccessBg && statusPill is not null)
                        {
                            var pillBg = (statusPill.Background as ISolidColorBrush)?.Color;
                            Check(pillBg != satSuccessBg,
                                $"{scenario}/{row.DisplayName}: relocated status pill should use muted tint instead of saturated SuccessTintBrush");
                        }
                        Check(visibleButtons.Count == 4
                            && visibleButtons.Any(x => x.Button.Classes.Contains("tree-action-more")),
                            $"{scenario}/{row.DisplayName}: expected 4 visible buttons including '...' on relocated row, got {visibleButtons.Count}");
                        foreach (var (btn, _) in visibleButtons)
                        {
                            Check(btn.Opacity < 0.9,
                                $"{scenario}/{row.DisplayName}: idle relocated row action button '{btn.Content ?? "..."}' should stay subdued (opacity={btn.Opacity:0.##})");
                        }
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
                        Check(btnRect.Right <= vBarRect.Left + 0.5,
                            $"{scenario}/{row.DisplayName}: action button overlaps scrollbar btn={btnRect} scrollbar={vBarRect}");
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

            // Verify selected/hovered relocated tree row and sidebar relocated entry restore clarity across Dark & Light.
            var cyberTreeRow = probeVm.DiskTreeRows.First(r => r.IsRelocatedJunction);
            var sidebarRelocList = probeWindow.FindControl<ItemsControl>("DiskTreeRelocatedList")!;
            foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                if (app is not null)
                    app.RequestedThemeVariant = theme;
                probeVm.SelectedDiskTreeRow = null;
                await LayoutProbeAsync();

                var primaryFg = (probeWindow.TryFindResource("PrimaryTextBrush", theme, out var pObj) && pObj is ISolidColorBrush pb)
                    ? pb.Color
                    : throw new InvalidOperationException($"Missing PrimaryTextBrush in {theme}");

                var cyberIdx = probeVm.IndexOfDiskTreeRow(cyberTreeRow.RowKey);
                var cyberContainer = itemsControl.ContainerFromIndex(cyberIdx);
                var cyberBorder = cyberContainer?.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("tree-row"));
                Check(cyberBorder is not null, $"{theme}: relocated tree row border missing");
                var cyberName = cyberBorder!.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("tree-name"));
                var cyberAction = cyberBorder!.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("tree-action") && b.IsEffectivelyVisible);

                probeVm.SelectedDiskTreeRow = cyberTreeRow;
                await LayoutProbeAsync();
                Check((cyberName.Foreground as ISolidColorBrush)?.Color == primaryFg && cyberAction.Opacity >= 0.99,
                    $"{theme}: selecting relocated tree row must restore primary text foreground and full button opacity");
                probeVm.SelectedDiskTreeRow = null;
                await LayoutProbeAsync();

                var sidebarEntryBorder = sidebarRelocList.GetVisualDescendants().OfType<Border>()
                    .FirstOrDefault(b => b.Classes.Contains("relocated-entry") && b.IsEffectivelyVisible);
                Check(sidebarEntryBorder is not null, $"{theme}: sidebar relocated-entry missing");
                var entryName = sidebarEntryBorder!.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("relocated-entry-name"));
                var entryBtn = sidebarEntryBorder!.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("tree-action"));
                Check((entryName.Foreground as ISolidColorBrush)?.Color != primaryFg && entryBtn.Opacity < 0.9,
                    $"{theme}: idle sidebar relocated entry should stay muted");
                sidebarEntryBorder!.Classes.Add("preview-hover");
                await LayoutProbeAsync();
                Check((entryName.Foreground as ISolidColorBrush)?.Color == primaryFg && entryBtn.Opacity >= 0.99,
                    $"{theme}: hovered sidebar relocated entry should restore primary text and button clarity");
                sidebarEntryBorder!.Classes.Remove("preview-hover");
                await LayoutProbeAsync();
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

            // Part 3: In-window multi-drive tabs (switching, state preservation, drive-scoped menu, exFAT, drive removal, responsive tab strip)
            var tabChecks = await VerifyInWindowDriveTabsAsync(probeWindow, probeVm, app);

            // Part 4: Live MainWindow sub-view toggle check (and restore in finally)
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
                + $"contextMenuChecks={contextMenuChecks} (all row kinds + sidebar relocated + shared '...' parity + zh/en + safe jump actions), "
                + $"{layoutMatrixCount} responsive tree layouts (920/1220/1400 x zh/en x dark/light with relocated action-button geometry), "
                + $"{dialogChecks} relocate/delete confirm dialog layouts verified, {tabChecks} in-window multi-drive tab checks passed "
                + "(12-drive wrapping, tree and breadcrumb scrollbar clearance), live sub-view switch verified.");
            return report.ToString();
        }
        finally
        {
            probeWindow.CloseActiveDiskTreeMenu();
            probeVm.ClearDiskSpaceItemHighlight();
            probeWindow.DataContext = null;
            probeWindow.Close();
            probeVm.Dispose();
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

    private static ScrollBar CheckScrollBar(ScrollViewer viewer, Orientation axis, string scenario)
    {
        var bar = viewer.GetVisualDescendants().OfType<ScrollBar>()
            .FirstOrDefault(b => b.Orientation == axis && b.IsEffectivelyVisible);
        Check(bar is not null && !viewer.AllowAutoHide, $"{scenario}: missing or overlay {axis} scrollbar");
        var track = Bounds(bar!, viewer);
        var viewport = Bounds(viewer.Presenter!, viewer);
        var vertical = axis == Orientation.Vertical;
        var thickness = vertical ? track.Width : track.Height;
        var gap = vertical ? track.Left - viewport.Right : track.Top - viewport.Bottom;
        Check(thickness is > 0 and <= 11 && gap >= -0.5 && viewport.Width > 0 && viewport.Height > 0,
            $"{scenario}: {axis} scrollbar={track} viewport={viewport}");
        return bar!;
    }

    private static void CheckDriveWrapping(Grid strip, string scenario)
    {
        var buttons = strip.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("drive-tab")).ToArray();
        Check(buttons.Length == 12 && !strip.GetVisualDescendants().OfType<ScrollViewer>().Any(),
            $"{scenario}: expected 12 drive buttons without a scroll viewer, got {buttons.Length}");
        var refresh = Bounds(strip.FindControl<Button>("DiskTreeRefreshDrivesButton")!, strip);
        var area = new Rect(strip.Bounds.Size);
        var first = Bounds(buttons[0], strip);
        Check(area.Inflate(1).Contains(refresh) && Math.Abs(refresh.Center.Y - first.Center.Y) <= 1,
            $"{scenario}: refresh button misaligned {refresh} first={first}");
        var previous = first;
        foreach (var button in buttons)
        {
            var rect = Bounds(button, strip);
            Check(rect.Height >= 31 && rect.Width > 0 && area.Inflate(1).Contains(rect) && rect.Right + 5 <= refresh.Left,
                $"{scenario}: clipped drive button={rect} strip={area} refresh={refresh}");
            foreach (var label in button.GetVisualDescendants().OfType<TextBlock>())
                Check(rect.Inflate(1).Contains(Bounds(label, strip)) && !label.TextLayout.TextLines.Any(l => l.HasCollapsed || l.HasOverflowed),
                    $"{scenario}: clipped drive label '{label.Text}' in {rect}");
            if (button != buttons[0])
            {
                var sameRow = Math.Abs(rect.Top - previous.Top) <= 1;
                var gap = sameRow ? rect.Left - previous.Right : rect.Top - previous.Bottom;
                Check(Math.Abs(gap - 6) <= 1 && (sameRow || Math.Abs(rect.Left - first.Left) <= 1),
                    $"{scenario}: uneven drive spacing previous={previous} current={rect}");
            }
            previous = rect;
        }
        Check(previous.Top > first.Bottom, $"{scenario}: drives did not wrap");
    }

    private static async Task<int> VerifyInWindowDriveTabsAsync(MainWindow probeWindow, MainViewModel hostVm, Application? app)
    {
        var checks = 0;

        // 1. Apply multi-drive snapshot (C: system NTFS, D: data NTFS, F: removable exFAT) into the main window tab strip
        var cInfo = new AnalyzableDriveOption(@"C:\", "System", DriveType.Fixed, "NTFS", 500L * 1024 * 1024 * 1024, 180L * 1024 * 1024 * 1024, isSystemDrive: true, isSsd: true);
        var dInfo = new AnalyzableDriveOption(@"D:\", "Data", DriveType.Fixed, "NTFS", 1000L * 1024 * 1024 * 1024, 420L * 1024 * 1024 * 1024, isSystemDrive: false, isSsd: true);
        var usbInfo = new AnalyzableDriveOption(@"F:\", "USB", DriveType.Removable, "exFAT", 64L * 1024 * 1024 * 1024, 30L * 1024 * 1024 * 1024, isSystemDrive: false, isSsd: null);

        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo, usbInfo]);
        Check(hostVm.DiskTreeDriveTabs.Count == 3, $"expected 3 drive tabs, got {hostVm.DiskTreeDriveTabs.Count}");
        var cTab = hostVm.TryGetDriveTab(@"C:\")!;
        var dTab = hostVm.TryGetDriveTab(@"D:\")!;
        var fTab = hostVm.TryGetDriveTab(@"F:\")!;
        Check(hostVm.ActiveDiskTreeDrive == cTab && cTab.IsSelectedTab && !dTab.IsSelectedTab && !fTab.IsSelectedTab,
            "system drive C: must remain the default active tab after applying drive snapshot");
        Check(cTab.TabState == DiskTreeDriveTabState.Scanned
            && dTab.TabState == DiskTreeDriveTabState.NotScanned && !dTab.IsDiskTreeScanning && !dTab.HasDiskTreeData
            && fTab.TabState == DiskTreeDriveTabState.NotScanned && !fTab.IsDiskTreeScanning && !fTab.HasDiskTreeData,
            $"non-system tabs must start in NotScanned state without auto-scanning: C={cTab.TabState}, D={dTab.TabState}, F={fTab.TabState}");
        checks++;

        // Preserve a selection on C: so we can verify state retention across tab switches
        var cRowCountBefore = cTab.DiskTreeRows.Count;
        var cSelectedBefore = cTab.DiskTreeRows.FirstOrDefault(r => r.Depth > 0);
        cTab.SelectedDiskTreeRow = cSelectedBefore;

        // 2. Populate synthetic D:\ NTFS drive tree (including a D: -> E: relocated folder) and switch to D: tab
        var dRoot = new DiskTreeNode(@"D:\", @"D:\", isDirectory: true, parent: null)
        {
            ChildrenLoaded = true,
            DirectFilesLoaded = true,
        };
        var games = new DiskTreeNode("Games", @"D:\Games", isDirectory: true, parent: dRoot)
        {
            SizeBytes = 120L * 1024 * 1024 * 1024,
            SubtreeFileCount = 2400,
            SubtreeDirCount = 80,
            ChildrenLoaded = true,
            DirectFilesLoaded = true,
        };
        var movedDir = new DiskTreeNode("MovedArchive", @"D:\MovedArchive", isDirectory: true, parent: dRoot)
        {
            SizeBytes = 0,
            IsReparsePoint = true,
            ReparseTag = DirectoryJunction.IoReparseTagMountPoint,
            ReparseTarget = @"E:\MovedArchive",
            ReparseTargetResolved = true,
            IsRelocatedJunction = true,
            IsManagedRelocation = true,
            ChildrenLoaded = true,
            DirectFilesLoaded = true,
        };
        dRoot.Children.Add(games);
        dRoot.Children.Add(movedDir);
        dRoot.SizeBytes = games.SizeBytes;
        dRoot.SubtreeFileCount = games.SubtreeFileCount;
        dRoot.SubtreeDirCount = games.SubtreeDirCount + 2;

        var dRelocated = new List<RelocatedDirectorySummary>
        {
            new(@"D:\MovedArchive", @"E:\MovedArchive", IsManaged: true, LinkExists: true, TargetExists: true, LastKnownBytes: 42L * 1024 * 1024 * 1024, RelocatedAtUtc: DateTimeOffset.UtcNow),
        };
        var dTargetDrives = new List<DriveOption>
        {
            new(@"C:\", 180L * 1024 * 1024 * 1024, isSsd: true),
            new(@"E:\", 900L * 1024 * 1024 * 1024, isSsd: false),
        };

        dTab.DiskTreeIndex.LoadSyntheticForProbe(dRoot, dInfo.TotalBytes, dInfo.FreeBytes, dRelocated);
        dTab.DiskTreeFlattener.ResetExpansion(dRoot.FullPath);
        dTab.RefreshTargetDrives(dTargetDrives);
        dTab.RebuildQuickJumps();
        dTab.RefreshDiskTreeRelocatedEntries();
        dTab.RefreshDiskTreeRows();
        dTab.UpdateSummaryCaption();

        hostVm.SelectDiskTreeDriveTab(dTab, autoScanIfFirstVisit: false);
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);

        Check(hostVm.ActiveDiskTreeDrive == dTab && dTab.IsSelectedTab && !cTab.IsSelectedTab,
            "switching to D: tab updates ActiveDiskTreeDrive and IsSelectedTab");
        Check(dTab.TabState == DiskTreeDriveTabState.Scanned
            && dTab.DiskTreeRows.Count == 3
            && dTab.DiskTreeQuickJumpItems.Count >= 2,
            $"in-window D: tab state={dTab.TabState} rows={dTab.DiskTreeRows.Count} quickJumps={dTab.DiskTreeQuickJumpItems.Count}");
        Check(dTab.RestoreButtonText.Contains('D', StringComparison.OrdinalIgnoreCase),
            $"D: tab sidebar restore label should reference D:, got '{dTab.RestoreButtonText}'");
        checks++;

        // Verify drive-letter scoped Restore menu label ("D" not "C")
        var relocatedRow = dTab.DiskTreeRows.First(r => r.IsRelocatedJunction);
        var menu = DiskTreeContextMenuBuilder.BuildRowMenu(relocatedRow, dTab, probeWindow);
        var restoreItem = menu.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Tag?.ToString(), DiskTreeMenuActionIds.Restore, StringComparison.Ordinal));
        Check(restoreItem is not null && (restoreItem.Header?.ToString()?.Contains('D') ?? false),
            $"non-C relocated row restore menu should mention D, got '{restoreItem?.Header}'");
        checks++;

        // Responsive layout checks of the in-window Drive Tab Strip + toolbar at 920px & 1220px across zh/en x dark/light
        var tabStrip = probeWindow.FindControl<Grid>("DiskTreeDriveTabStrip")!;
        var header = probeWindow.FindControl<Border>("DiskTreeTableHeader")!;
        var scanBtn = probeWindow.FindControl<Button>("DiskTreeScanButton")!;
        var hideToggle = probeWindow.FindControl<ToggleButton>("DiskTreeHideSmallToggle")!;
        var breadcrumbs = (ScrollViewer)probeWindow.FindControl<Border>("DiskTreeBreadcrumbBar")!.Child!;
        var tree = probeWindow.FindControl<ScrollViewer>("DiskTreeScrollViewer")!;
        var extraDrives = "GHIJKLMNO".Select(letter => new AnalyzableDriveOption(
            $"{letter}:", "Archive", DriveType.Fixed, "NTFS", dInfo.TotalBytes, dInfo.FreeBytes, false, true));
        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo, usbInfo, .. extraDrives]);
        var deepPath = dInfo.Root + string.Join('\\', Enumerable.Repeat("Long breadcrumb segment", 10));

        foreach (var width in new[] { 920, 1220 })
        foreach (var lang in new[] { "zh", "en" })
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            probeWindow.Width = width;
            probeWindow.Height = width == 920 ? 620 : 900;
            Localizer.Language = lang;
            if (app is not null)
                app.RequestedThemeVariant = theme;
            // The isolated host skips MainViewModel's LanguageChanged subscription.
            dTab.NotifyLanguageChanged();
            dTab.DiskTreeBreadcrumbs.Replace(DiskTreeBreadcrumbsBuilder.Build(deepPath, dInfo.Root));
            await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);
            await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Background);

            var scenario = $"DriveTabs/{width}/{lang}/{theme}";
            LocalizationProbe.CheckVisibleText(probeWindow, scenario);
            var expectedBadge = lang == "zh" ? "已用 58%" : "58% used";
            Check(hostVm.DiskSpaceHeroBadgeText == expectedBadge && probeWindow.GetVisualDescendants()
                .OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == expectedBadge),
                $"{scenario}: expected visible usage badge '{expectedBadge}'");
            CheckDriveWrapping(tabStrip, scenario);
            CheckScrollBar(breadcrumbs, Orientation.Horizontal, scenario);
            Check(tree.IsEffectivelyVisible && tree.Bounds.Height >= 36,
                $"{scenario}: no room for a tree row below wrapped drives, tree={tree.Bounds}");
            var winRect = new Rect(probeWindow.ClientSize);
            var stripRect = Bounds(tabStrip, probeWindow);
            var scanRect = Bounds(scanBtn, probeWindow);
            var hideRect = Bounds(hideToggle, probeWindow);
            var headerRect = Bounds(header, probeWindow);

            Check(tabStrip.IsEffectivelyVisible && stripRect.Height >= 24 && stripRect.Width > 100,
                $"{scenario}: drive tab strip collapsed {stripRect}");
            Check(winRect.Inflate(1).Contains(stripRect) && winRect.Inflate(1).Contains(scanRect)
                && winRect.Inflate(1).Contains(hideRect) && winRect.Inflate(1).Contains(headerRect),
                $"{scenario}: controls outside window bounds");
            Check(stripRect.Bottom <= scanRect.Top + 1,
                $"{scenario}: drive tab strip overlaps toolbar controls strip={stripRect} scan={scanRect}");
            Check(scanRect.Right + 4 <= hideRect.Left,
                $"{scenario}: toolbar overlap scan={scanRect} hide={hideRect}");
            checks++;
        }

        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo, usbInfo]);

        // 3. Populate non-NTFS removable F: tab and verify Relocate is disabled while Delete stays enabled
        var fRoot = new DiskTreeNode(@"F:\", @"F:\", isDirectory: true, parent: null) { ChildrenLoaded = true, DirectFilesLoaded = true };
        var photos = new DiskTreeNode("Photos", @"F:\Photos", isDirectory: true, parent: fRoot) { SizeBytes = 5L * 1024 * 1024 * 1024, SubtreeFileCount = 200, ChildrenLoaded = true, DirectFilesLoaded = true };
        fRoot.Children.Add(photos);
        fRoot.SizeBytes = photos.SizeBytes;
        fRoot.SubtreeFileCount = photos.SubtreeFileCount;
        fRoot.SubtreeDirCount = 1;
        fTab.DiskTreeIndex.LoadSyntheticForProbe(fRoot, usbInfo.TotalBytes, usbInfo.FreeBytes);
        fTab.DiskTreeFlattener.ResetExpansion(fRoot.FullPath);
        fTab.RefreshDiskTreeRows();

        var photosRow = fTab.DiskTreeRows.First(r => r.DisplayName == "Photos");
        Check(!fTab.SupportsRelocation && !fTab.HasDiskTreeTargetDrives && !photosRow.CanRelocate && photosRow.CanDelete,
            "removable exFAT drive must disable Relocate while keeping Delete enabled");
        checks++;

        // Switch F: -> C: and verify C: preserved its rows & selected row
        hostVm.SelectDiskTreeDriveTab(fTab, autoScanIfFirstVisit: false);
        Check(hostVm.ActiveDiskTreeDrive == fTab && fTab.IsSelectedTab, "switched active tab to F:");
        hostVm.SelectDiskTreeDriveTab(cTab, autoScanIfFirstVisit: false);
        Check(hostVm.ActiveDiskTreeDrive == cTab
            && cTab.DiskTreeRows.Count == cRowCountBefore
            && ReferenceEquals(cTab.SelectedDiskTreeRow, cSelectedBefore),
            "switching back to C: must preserve rows and selected row");
        checks++;

        // 4. Verify drive removal handling (removing active tab falls back cleanly to C:, removing inactive tab leaves active tab intact)
        hostVm.SelectDiskTreeDriveTab(fTab, autoScanIfFirstVisit: false);
        Check(hostVm.ActiveDiskTreeDrive == fTab, "F: active before simulated unplug");
        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo]);
        Check(hostVm.DiskTreeDriveTabs.Count == 2
            && hostVm.TryGetDriveTab(@"F:\") is null
            && hostVm.ActiveDiskTreeDrive == cTab
            && cTab.IsSelectedTab
            && fTab.IsUnavailable && !fTab.HasDiskTreeData && fTab.DiskTreeRows.Count == 0,
            "removing active drive tab must clear stale state, remove tab, and fall back to C:");
        checks++;

        // Re-add F:, switch to D:, then remove F: while inactive -> D: remains active & intact
        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo, usbInfo]);
        var fTabReadded = hostVm.TryGetDriveTab(@"F:\");
        Check(fTabReadded is not null && fTabReadded.TabState == DiskTreeDriveTabState.NotScanned,
            "re-added drive tab starts fresh in NotScanned state");
        hostVm.SelectDiskTreeDriveTab(dTab, autoScanIfFirstVisit: false);
        hostVm.ApplyAnalyzableDrivesSnapshot([cInfo, dInfo]);
        Check(hostVm.DiskTreeDriveTabs.Count == 2
            && hostVm.ActiveDiskTreeDrive == dTab
            && dTab.DiskTreeRows.Count == 3,
            "removing inactive drive tab must keep active D: tab intact");
        checks++;

        // Verify MarkUnavailable state on a detached tab hides Start Scan placeholder and clears rows
        dTab.MarkUnavailable();
        Check(dTab.TabState == DiskTreeDriveTabState.Unavailable
            && dTab.IsUnavailable
            && !dTab.HasDiskTreeData
            && dTab.DiskTreeRows.Count == 0
            && !dTab.ShowStartScanInEmptyPlaceholder,
            "MarkUnavailable must transition tab to Unavailable, clear rows, and hide start-scan CTA");
        hostVm.SelectDiskTreeDriveTab(cTab, autoScanIfFirstVisit: false);
        checks++;

        // 3. Verify unscanned DiskTreeIndexService isolates relocated entries by explicit scopeRootOverride
        var fakeStore = new ProbeRelocationRecordStore(
        [
            new RelocatedDirectoryRecord { SourcePath = @"C:\Games\Alpha", TargetPath = @"D:\Games\Alpha", LastKnownBytes = 10L * 1024 * 1024 * 1024, RelocatedAtUtc = DateTimeOffset.UtcNow },
            new RelocatedDirectoryRecord { SourcePath = @"D:\Games\Beta", TargetPath = @"E:\Games\Beta", LastKnownBytes = 20L * 1024 * 1024 * 1024, RelocatedAtUtc = DateTimeOffset.UtcNow },
        ]);
        var unscannedIndex = new DiskTreeIndexService(fakeStore);
        Check(!unscannedIndex.HasIndex && string.IsNullOrEmpty(unscannedIndex.RootPath),
            "unscanned DiskTreeIndexService starts with empty RootPath");
        var dScoped = unscannedIndex.GetRelocatedDirectories(@"D:\");
        Check(dScoped.Count == 1 && dScoped[0].SourcePath.Equals(@"D:\Games\Beta", StringComparison.OrdinalIgnoreCase),
            $"unscanned D: scope leaked cross-drive records: [{string.Join(", ", dScoped.Select(x => x.SourcePath))}]");
        var cScoped = unscannedIndex.GetRelocatedDirectories(@"C:\");
        Check(cScoped.Count == 1 && cScoped[0].SourcePath.Equals(@"C:\Games\Alpha", StringComparison.OrdinalIgnoreCase),
            $"unscanned C: scope leaked cross-drive records: [{string.Join(", ", cScoped.Select(x => x.SourcePath))}]");
        var eScoped = unscannedIndex.GetRelocatedDirectories(@"E:\");
        Check(eScoped.Count == 0,
            $"unscanned E: scope should be empty, got {eScoped.Count}");
        checks++;

        // 4. Verify JumpToDedicatedMigratorAsync switches MainViewModel to DiskSpaceTabIndex + Cleanup sub-view
        var savedHostTab = hostVm.SelectedTabIndex;
        var savedHostSubView = hostVm.DiskSpaceSubView;
        try
        {
            hostVm.SelectedTabIndex = 0;
            hostVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
            await hostVm.JumpToDedicatedMigratorAsync("DeveloperRelocationGradleName");
            Check(hostVm.SelectedTabIndex == MainViewModel.DiskSpaceTabIndex
                && hostVm.DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup,
                $"JumpToDedicatedMigratorAsync must switch to DiskSpace tab Cleanup view, got tab={hostVm.SelectedTabIndex} subView={hostVm.DiskSpaceSubView}");
            checks++;
        }
        finally
        {
            hostVm.DiskSpaceSubView = savedHostSubView;
            hostVm.SelectedTabIndex = savedHostTab;
        }

        // 5. Verify non-C drive confirm dialogs format actual source drive letter (D:) in both zh and en
        var dGuard = new DiskPathGuardResult(@"D:\MovedArchive", DiskPathTier.Tier2Standard, "Standard", [], [], []);
        var dRestorePlan = new DiskTreeOperationPlan(
            @"D:\MovedArchive",
            DiskPathAction.Restore,
            CanProceed: true,
            dGuard,
            new RelocationRouteInfo(@"D:\MovedArchive", @"D:\MovedArchive", RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"E:\MovedArchive"),
            @"D:\MovedArchive",
            42L * 1024 * 1024 * 1024,
            420L * 1024 * 1024 * 1024,
            IsSourceJunction: true,
            CurrentJunctionTarget: @"E:\MovedArchive",
            ValidationErrors: []);
        var dRetargetPlan = new DiskTreeOperationPlan(
            @"D:\MovedArchive",
            DiskPathAction.Relocate,
            CanProceed: true,
            dGuard,
            new RelocationRouteInfo(@"D:\MovedArchive", @"F:\MovedArchive", RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"E:\MovedArchive"),
            @"F:\MovedArchive",
            42L * 1024 * 1024 * 1024,
            900L * 1024 * 1024 * 1024,
            IsSourceJunction: true,
            CurrentJunctionTarget: @"E:\MovedArchive",
            ValidationErrors: []);
        var dDeletePlan = new DiskTreeOperationPlan(
            @"D:\MovedArchive",
            DiskPathAction.DeleteLinkOnly,
            CanProceed: true,
            dGuard,
            new RelocationRouteInfo(@"D:\MovedArchive", null, RelocationRouteKind.DirectoryJunction, null, null, true, false, true, @"E:\MovedArchive"),
            null,
            0,
            0,
            IsSourceJunction: true,
            CurrentJunctionTarget: @"E:\MovedArchive",
            ValidationErrors: []);
        var retargetDrives = new List<DriveOption> { new(@"F:\", 900L * 1024 * 1024 * 1024, isSsd: false) };

        foreach (var lang in new[] { "zh", "en" })
        {
            Localizer.Language = lang;
            var expectedDriveToken = lang == "zh" ? "D 盘" : "D:";
            var forbiddenDriveToken = lang == "zh" ? "C 盘" : "C:";
            var forbiddenSystemToken = lang == "zh" ? "系统盘" : "system drive";

            var restoreVm = new DiskTreeRelocateConfirmViewModel(dRestorePlan, dTargetDrives);
            Check(restoreVm.TitleText.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !restoreVm.TitleText.Contains(forbiddenDriveToken, StringComparison.Ordinal)
                && !restoreVm.TitleText.Contains(forbiddenSystemToken, StringComparison.OrdinalIgnoreCase),
                $"{lang}/non-C restore title mismatch: '{restoreVm.TitleText}'");
            Check(restoreVm.SubtitleText.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !restoreVm.SubtitleText.Contains(forbiddenDriveToken, StringComparison.Ordinal)
                && !restoreVm.SubtitleText.Contains(forbiddenSystemToken, StringComparison.OrdinalIgnoreCase),
                $"{lang}/non-C restore subtitle mismatch: '{restoreVm.SubtitleText}'");

            var retargetVm = new DiskTreeRelocateConfirmViewModel(dRetargetPlan, retargetDrives);
            Check(retargetVm.SubtitleText.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !retargetVm.SubtitleText.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C retarget subtitle mismatch: '{retargetVm.SubtitleText}'");

            var deleteVm = new DiskTreeDeleteConfirmViewModel(dDeletePlan, isDirectory: true, fileCount: 100, dirCount: 10, junctionTargetBytes: 42L * 1024 * 1024 * 1024);
            Check(deleteVm.SubtitleText.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !deleteVm.SubtitleText.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete junction subtitle mismatch: '{deleteVm.SubtitleText}'");
            Check(deleteVm.LinkOnlyOptionTitle.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !deleteVm.LinkOnlyOptionTitle.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete link-only title mismatch: '{deleteVm.LinkOnlyOptionTitle}'");
            Check(deleteVm.LinkOnlyOptionSubtitle.Contains(expectedDriveToken, StringComparison.Ordinal)
                && deleteVm.LinkOnlyOptionSubtitle.Contains(@"E:\MovedArchive", StringComparison.Ordinal)
                && !deleteVm.LinkOnlyOptionSubtitle.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete link-only subtitle mismatch: '{deleteVm.LinkOnlyOptionSubtitle}'");
            Check(deleteVm.LinkAndTargetOptionSubtitle.Contains(expectedDriveToken, StringComparison.Ordinal)
                && deleteVm.LinkAndTargetOptionSubtitle.Contains(@"E:\MovedArchive", StringComparison.Ordinal)
                && !deleteVm.LinkAndTargetOptionSubtitle.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete link+target (with size) subtitle mismatch: '{deleteVm.LinkAndTargetOptionSubtitle}'");
            deleteVm.IsDeleteLinkAndTarget = true;
            Check(deleteVm.EffectiveRiskText.Contains(expectedDriveToken, StringComparison.Ordinal)
                && !deleteVm.EffectiveRiskText.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete guard risk text mismatch: '{deleteVm.EffectiveRiskText}'");

            var deleteNoSizeVm = new DiskTreeDeleteConfirmViewModel(dDeletePlan, isDirectory: true, fileCount: 100, dirCount: 10, junctionTargetBytes: 0);
            Check(deleteNoSizeVm.LinkAndTargetOptionSubtitle.Contains(expectedDriveToken, StringComparison.Ordinal)
                && deleteNoSizeVm.LinkAndTargetOptionSubtitle.Contains(@"E:\MovedArchive", StringComparison.Ordinal)
                && !deleteNoSizeVm.LinkAndTargetOptionSubtitle.Contains(forbiddenDriveToken, StringComparison.Ordinal),
                $"{lang}/non-C delete link+target (no size) subtitle mismatch: '{deleteNoSizeVm.LinkAndTargetOptionSubtitle}'");
            checks++;
        }

        return checks;
    }

    private sealed class ProbeRelocationRecordStore(IReadOnlyList<RelocatedDirectoryRecord> records) : IRelocationRecordStore
    {
        public IReadOnlyList<RelocatedDirectoryRecord> GetAll() => records;
        public bool ContainsSource(string sourcePath) =>
            records.Any(r => string.Equals(r.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
        public void Upsert(string sourcePath, string targetPath, long lastKnownBytes) { }
        public void Remove(string sourcePath) { }
    }

    private static async Task<int> VerifyContextMenusAsync(
        MainWindow probeWindow,
        MainViewModel probeVm,
        DiskTreeNode root,
        Func<Task> layoutProbeAsync
    )
    {
        var checks = 0;

        // 1. Explorer argument builder (directory opens directly; files use /select, without launching Explorer).
        Check(MainViewModel.BuildExplorerArguments(@"C:\", selectItem: false) == @"C:\",
            "root directory Explorer args");
        Check(MainViewModel.BuildExplorerArguments(@"C:\Program Files\Adobe Studio", selectItem: false) == "\"C:\\Program Files\\Adobe Studio\"",
            "subdirectory opens directly in Explorer");
        Check(MainViewModel.BuildExplorerArguments(@"D:\Games\Cyberpunk2077", selectItem: false) == "\"D:\\Games\\Cyberpunk2077\"",
            "relocated target opens directly in Explorer");
        Check(MainViewModel.BuildExplorerArguments(@"C:\Games\shader-pack.pak", selectItem: true) == "/select,\"C:\\Games\\shader-pack.pak\"",
            "single file uses /select, in Explorer");
        checks++;

        // Prepare tree so all row kinds (root, normal dir, relocated junction, dedicated user folder,
        // dedicated dev cache, <Files> bucket, normal file, protected file, Tier 0 protected dir) are present.
        var userProfile = DirectoryJunction.NormalizeDisplayPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var gamesPath = Path.Join(root.FullPath, "Games");
        var cyberpunkPath = Path.Join(gamesPath, "Cyberpunk2077");
        var windowsPath = Path.Join(root.FullPath, "Windows");
        var downloadsPath = Path.Join(userProfile, "Downloads");
        var gradlePath = Path.Join(userProfile, ".gradle");

        probeVm.DiskTreeFlattener.ResetExpansion(root.FullPath);
        probeVm.DiskTreeFlattener.SetDirExpanded(gamesPath, true);
        probeVm.DiskTreeFlattener.SetBucketExpanded(root.FullPath, true);
        if (probeVm.DiskTreeIndex.FindNode(userProfile) is { } userNode)
            probeVm.DiskTreeFlattener.ExpandAncestorChain(userNode, expandSelf: true);
        probeVm.RefreshDiskTreeRows();
        await layoutProbeAsync();

        static List<MenuItem> ExtractAndValidateMenu(MenuFlyout flyout, string scenario)
        {
            Check(flyout.Items.Count > 0, $"{scenario}: menu is empty");
            Check(flyout.Items[0] is MenuItem, $"{scenario}: leading separator");
            Check(flyout.Items[^1] is MenuItem, $"{scenario}: trailing separator");

            var prevWasSep = false;
            var items = new List<MenuItem>();
            foreach (var obj in flyout.Items)
            {
                if (obj is Separator)
                {
                    Check(!prevWasSep, $"{scenario}: consecutive separators");
                    prevWasSep = true;
                    continue;
                }

                prevWasSep = false;
                Check(obj is MenuItem, $"{scenario}: unexpected menu entry {obj?.GetType().Name}");
                var mi = (MenuItem)obj!;
                var header = mi.Header as string;
                Check(!string.IsNullOrWhiteSpace(header)
                    && !header!.StartsWith("DiskTree", StringComparison.Ordinal)
                    && !header.Equals("AiAsk", StringComparison.Ordinal)
                    && !header.Contains(":DiskTree", StringComparison.Ordinal),
                    $"{scenario}: missing or unlocalized header '{header}' for tag '{mi.Tag}'");
                Check(mi.Tag is string tag && tag.Length > 0, $"{scenario}: missing action Tag on '{header}'");
                items.Add(mi);
            }
            return items;
        }

        static void AssertMenuSpec(
            List<MenuItem> items,
            (string Id, bool Enabled)[] expected,
            string scenario
        )
        {
            var actualIds = items.Select(i => (string)i.Tag!).ToArray();
            var expectedIds = expected.Select(e => e.Id).ToArray();
            Check(actualIds.SequenceEqual(expectedIds),
                $"{scenario}: menu IDs mismatch. actual=[{string.Join(",", actualIds)}] expected=[{string.Join(",", expectedIds)}]");
            for (var i = 0; i < expected.Length; i++)
            {
                Check(items[i].IsEnabled == expected[i].Enabled,
                    $"{scenario}: item '{expected[i].Id}' IsEnabled={items[i].IsEnabled}, expected={expected[i].Enabled}");
                if (!expected[i].Enabled)
                {
                    var tip = ToolTip.GetTip(items[i]) as string;
                    Check(!string.IsNullOrWhiteSpace(tip),
                        $"{scenario}: disabled item '{expected[i].Id}' missing explanatory tooltip");
                }
            }
        }

        // 2. Verify menu composition, enablement, and zh/en localization for every row type + sidebar entry.
        var headersByLang = new Dictionary<string, Dictionary<string, string>>();
        foreach (var lang in new[] { "zh", "en" })
        {
            Localizer.Language = lang;
            probeVm.RefreshDiskTreeRows();
            await layoutProbeAsync();

            var capturedHeaders = new Dictionary<string, string>(StringComparer.Ordinal);
            headersByLang[lang] = capturedHeaders;
            void CaptureHeaders(List<MenuItem> menuItems)
            {
                foreach (var mi in menuItems)
                    capturedHeaders[(string)mi.Tag!] = (string)mi.Header!;
            }

            DiskTreeRow FindRow(Func<DiskTreeRow, bool> pred, string name)
            {
                var found = probeVm.DiskTreeRows.FirstOrDefault(pred);
                Check(found is not null, $"{lang}: missing synthetic row '{name}'");
                return found!;
            }

            var rootRow = FindRow(r => r.IsRoot, "root");
            var gamesRow = FindRow(r => r.IsDirectoryRow && string.Equals(r.FullPath, gamesPath, StringComparison.OrdinalIgnoreCase), "Games");
            var relocatedRow = FindRow(r => r.IsRelocatedJunction && string.Equals(r.FullPath, cyberpunkPath, StringComparison.OrdinalIgnoreCase), "Cyberpunk2077");
            var downloadsRow = FindRow(r => r.IsDirectoryRow && string.Equals(r.FullPath, downloadsPath, StringComparison.OrdinalIgnoreCase), "Downloads");
            var gradleRow = FindRow(r => r.IsDirectoryRow && string.Equals(r.FullPath, gradlePath, StringComparison.OrdinalIgnoreCase), ".gradle");
            var bucketRow = FindRow(r => r.IsBucketRow && string.Equals(r.FullPath, root.FullPath, StringComparison.OrdinalIgnoreCase), "<Files>");
            var normalFileRow = FindRow(r => r.IsFileRow && r.DisplayName.Equals("big-root-archive.iso", StringComparison.OrdinalIgnoreCase), "big-root-archive.iso");
            var protectedFileRow = FindRow(r => r.IsFileRow && r.DisplayName.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase), "pagefile.sys");
            var protectedDirRow = FindRow(r => r.IsDirectoryRow && string.Equals(r.FullPath, windowsPath, StringComparison.OrdinalIgnoreCase), "Windows");

            var rootItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(rootRow, probeVm, probeWindow), $"{lang}/root");
            AssertMenuSpec(rootItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/root");
            CaptureHeaders(rootItems);

            var gamesItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(gamesRow, probeVm, probeWindow), $"{lang}/normal_dir");
            AssertMenuSpec(gamesItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.Relocate, true),
                (DiskTreeMenuActionIds.Delete, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/normal_dir");
            CaptureHeaders(gamesItems);

            var relocatedItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(relocatedRow, probeVm, probeWindow), $"{lang}/relocated");
            AssertMenuSpec(relocatedItems,
            [
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.Restore, true),
                (DiskTreeMenuActionIds.Retarget, true),
                (DiskTreeMenuActionIds.Delete, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.OpenTarget, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.CopyTargetPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/relocated");
            CaptureHeaders(relocatedItems);

            Check(downloadsRow.HasDedicatedMigrator && downloadsRow.RouteKind == RelocationRouteKind.UserFolderShellRedirect,
                $"{lang}: Downloads should match UserFolderShellRedirect dedicated migrator");
            var downloadsItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(downloadsRow, probeVm, probeWindow), $"{lang}/downloads");
            AssertMenuSpec(downloadsItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.JumpDedicated, true),
                (DiskTreeMenuActionIds.Relocate, true),
                (DiskTreeMenuActionIds.Delete, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/downloads");
            CaptureHeaders(downloadsItems);

            Check(gradleRow.HasDedicatedMigrator && gradleRow.RouteKind == RelocationRouteKind.DedicatedDeveloperCache,
                $"{lang}: .gradle should match DedicatedDeveloperCache migrator");
            var gradleItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(gradleRow, probeVm, probeWindow), $"{lang}/gradle");
            AssertMenuSpec(gradleItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.JumpDedicated, true),
                (DiskTreeMenuActionIds.Relocate, true),
                (DiskTreeMenuActionIds.Delete, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/gradle");

            var bucketItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(bucketRow, probeVm, probeWindow), $"{lang}/bucket");
            AssertMenuSpec(bucketItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
            ], $"{lang}/bucket");

            var normalFileItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(normalFileRow, probeVm, probeWindow), $"{lang}/normal_file");
            AssertMenuSpec(normalFileItems,
            [
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.Delete, true),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/normal_file");

            var protectedFileItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(protectedFileRow, probeVm, probeWindow), $"{lang}/protected_file");
            AssertMenuSpec(protectedFileItems,
            [
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.Delete, false),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/protected_file");

            var protectedDirItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRowMenu(protectedDirRow, probeVm, probeWindow), $"{lang}/protected_dir");
            AssertMenuSpec(protectedDirItems,
            [
                (DiskTreeMenuActionIds.ToggleExpand, true),
                (DiskTreeMenuActionIds.JumpParent, true),
                (DiskTreeMenuActionIds.Relocate, false),
                (DiskTreeMenuActionIds.Delete, false),
                (DiskTreeMenuActionIds.OpenExplorer, true),
                (DiskTreeMenuActionIds.CopyPath, true),
                (DiskTreeMenuActionIds.Rescan, true),
                (DiskTreeMenuActionIds.AskAi, true),
            ], $"{lang}/protected_dir");

            Check(probeVm.DiskTreeRelocatedEntries.Count >= 1, $"{lang}: missing sidebar relocated entries");
            var sidebarEntry = probeVm.DiskTreeRelocatedEntries[0];
            var sidebarItems = ExtractAndValidateMenu(DiskTreeContextMenuBuilder.BuildRelocatedEntryMenu(sidebarEntry, probeVm), $"{lang}/sidebar_relocated");
            AssertMenuSpec(sidebarItems,
            [
                (DiskTreeMenuActionIds.LocateInTree, true),
                (DiskTreeMenuActionIds.Restore, true),
                (DiskTreeMenuActionIds.OpenTarget, true),
                (DiskTreeMenuActionIds.OpenSource, true),
                (DiskTreeMenuActionIds.CopyTargetPath, true),
            ], $"{lang}/sidebar_relocated");
            CaptureHeaders(sidebarItems);

            checks += 10;
        }

        // Verify zh and en localizations actually differ across all captured action IDs.
        foreach (var (actionId, zhHeader) in headersByLang["zh"])
        {
            Check(headersByLang["en"].TryGetValue(actionId, out var enHeader) && !string.Equals(zhHeader, enHeader, StringComparison.Ordinal),
                $"context menu action '{actionId}' did not localize distinctly between zh ('{zhHeader}') and en ('{enHeader}')");
        }
        checks++;

        // 3. Live popup interaction tests: auto-selection, shared '...' button parity, safe jump actions, and clean close.
        var itemsControl = probeWindow.FindControl<ItemsControl>("DiskTreeItemsControl")!;
        Border FindRowBorder(string rowKey)
        {
            var idx = probeVm.IndexOfDiskTreeRow(rowKey);
            Check(idx >= 0, $"row '{rowKey}' not found in DiskTreeRows");
            probeWindow.ScrollDiskTreeRowIntoView(idx);
            var container = itemsControl.ContainerFromIndex(idx);
            var border = container?.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("tree-row"));
            Check(border is not null, $"realized tree-row border not found for '{rowKey}'");
            return border!;
        }

        MenuItem FindMenuItem(MenuFlyout flyout, string actionId)
        {
            var mi = flyout.Items.OfType<MenuItem>().FirstOrDefault(i => string.Equals(i.Tag as string, actionId, StringComparison.Ordinal));
            Check(mi is not null, $"menu item '{actionId}' not found in open flyout");
            return mi!;
        }

        async Task ExecuteMenuItemAsync(MenuFlyout flyout, string actionId)
        {
            var mi = FindMenuItem(flyout, actionId);
            Check(mi.IsEnabled && mi.Command is not null, $"menu item '{actionId}' is not executable");
            var cmd = mi.Command!;
            var param = mi.CommandParameter;
            probeWindow.CloseActiveDiskTreeMenu();
            if (cmd is CommunityToolkit.Mvvm.Input.IAsyncRelayCommand asyncCmd)
                await asyncCmd.ExecuteAsync(param);
            else
                cmd.Execute(param);
            await layoutProbeAsync();
        }

        // 3a. Right-click auto-selects row + updates breadcrumbs + matches '...' overflow button menu identically.
        probeVm.SelectedDiskTreeRow = probeVm.DiskTreeRows[0];
        var gamesRowLive = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, gamesPath, StringComparison.OrdinalIgnoreCase));
        var gamesBorder = FindRowBorder(gamesRowLive.RowKey);
        var ctxFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(gamesBorder, gamesRowLive)!;
        await layoutProbeAsync();
        Check(probeVm.SelectedDiskTreeRow == gamesRowLive && gamesRowLive.IsSelected,
            "right-click context menu must auto-select the target row");
        Check(probeVm.DiskTreeBreadcrumbs[^1].Label.Equals("Games", StringComparison.OrdinalIgnoreCase),
            "right-click context menu must update breadcrumbs to the selected row");
        Check(probeWindow.ActiveDiskTreeMenuFlyout == ctxFlyout && ctxFlyout.IsOpen,
            "context menu flyout should be open");

        var ctxSnapshot = ctxFlyout.Items.OfType<MenuItem>()
            .Select(m => ((string)m.Tag!, (string)m.Header!, m.IsEnabled)).ToList();
        var moreButton = gamesBorder.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("tree-action-more"));
        Check(moreButton is not null, "Games row missing '...' overflow button");
        var moreFlyout = probeWindow.OpenDiskTreeMoreButtonMenuForProbe(moreButton!, gamesRowLive)!;
        await layoutProbeAsync();
        Check(!ctxFlyout.IsOpen && probeWindow.ActiveDiskTreeMenuFlyout == moreFlyout && moreFlyout.IsOpen,
            "opening '...' menu should close previous context menu and open the shared menu");
        var moreSnapshot = moreFlyout.Items.OfType<MenuItem>()
            .Select(m => ((string)m.Tag!, (string)m.Header!, m.IsEnabled)).ToList();
        Check(ctxSnapshot.SequenceEqual(moreSnapshot),
            "right-click context menu and '...' button must produce identical menu items");
        checks++;

        // 3b. Collapse and re-expand via context menu 'toggle_expand'.
        Check(gamesRowLive.IsExpanded, "Games initially expanded before collapse menu action");
        await ExecuteMenuItemAsync(moreFlyout, DiskTreeMenuActionIds.ToggleExpand);
        var collapsedGames = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, gamesPath, StringComparison.OrdinalIgnoreCase));
        Check(!collapsedGames.IsExpanded && !probeVm.DiskTreeRows.Any(r => string.Equals(r.FullPath, cyberpunkPath, StringComparison.OrdinalIgnoreCase)),
            "context menu Collapse should collapse Games and hide children");

        var collapsedGamesBorder = FindRowBorder(collapsedGames.RowKey);
        var reexpandFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(collapsedGamesBorder, collapsedGames)!;
        await layoutProbeAsync();
        Check((string)FindMenuItem(reexpandFlyout, DiskTreeMenuActionIds.ToggleExpand).Header! == Localizer.Get("DiskTreeMenuExpand"),
            "collapsed row context menu should show Expand label");
        await ExecuteMenuItemAsync(reexpandFlyout, DiskTreeMenuActionIds.ToggleExpand);
        Check(probeVm.DiskTreeRows.Any(r => string.Equals(r.FullPath, cyberpunkPath, StringComparison.OrdinalIgnoreCase)),
            "context menu Expand should re-expand Games and show Cyberpunk2077");
        checks++;

        // 3c. Jump to parent folder from a relocated subdirectory.
        var cyberRow = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, cyberpunkPath, StringComparison.OrdinalIgnoreCase));
        var cyberBorder = FindRowBorder(cyberRow.RowKey);
        var cyberFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(cyberBorder, cyberRow)!;
        await layoutProbeAsync();
        Check(probeVm.SelectedDiskTreeRow == cyberRow, "right-click selected Cyberpunk2077");
        await ExecuteMenuItemAsync(cyberFlyout, DiskTreeMenuActionIds.JumpParent);
        Check(probeVm.SelectedDiskTreeRow is not null
            && string.Equals(probeVm.SelectedDiskTreeRow.FullPath, gamesPath, StringComparison.OrdinalIgnoreCase),
            $"JumpParent from Cyberpunk2077 should select Games, got '{probeVm.SelectedDiskTreeRow?.FullPath}'");
        checks++;

        // 3d. Jump to parent folder from a single file row (goes to owning directory, not stuck on <Files> bucket).
        var isoRow = probeVm.DiskTreeRows.First(r => r.IsFileRow && r.DisplayName.Equals("big-root-archive.iso", StringComparison.OrdinalIgnoreCase));
        var isoBorder = FindRowBorder(isoRow.RowKey);
        var isoFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(isoBorder, isoRow)!;
        await layoutProbeAsync();
        await ExecuteMenuItemAsync(isoFlyout, DiskTreeMenuActionIds.JumpParent);
        Check(probeVm.SelectedDiskTreeRow is not null && probeVm.SelectedDiskTreeRow.IsRoot,
            $"JumpParent from root direct file should select root dir, got '{probeVm.SelectedDiskTreeRow?.RowKey}'");
        checks++;

        // 3e. Sidebar relocated entry context menu 'locate_in_tree'.
        var sidebarList = probeWindow.FindControl<ItemsControl>("DiskTreeRelocatedList")!;
        var sidebarBorder = sidebarList.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("relocated-entry"));
        Check(sidebarBorder?.DataContext is DiskTreeRelocatedEntry, "realized sidebar relocated entry not found");
        var relocatedSidebarEntry = (DiskTreeRelocatedEntry)sidebarBorder!.DataContext!;
        var sidebarFlyout = probeWindow.OpenRelocatedEntryContextMenuForProbe(sidebarBorder, relocatedSidebarEntry)!;
        await layoutProbeAsync();
        Check(sidebarFlyout.IsOpen, "sidebar relocated entry context menu should open");
        await ExecuteMenuItemAsync(sidebarFlyout, DiskTreeMenuActionIds.LocateInTree);
        Check(probeVm.SelectedDiskTreeRow is not null
            && string.Equals(probeVm.SelectedDiskTreeRow.FullPath, relocatedSidebarEntry.SourcePath, StringComparison.OrdinalIgnoreCase),
            $"sidebar LocateInTree should select '{relocatedSidebarEntry.SourcePath}', got '{probeVm.SelectedDiskTreeRow?.FullPath}'");
        checks++;

        // 3f. Jump to native migrator from Downloads & .gradle rows: switches to Cleanup sub-view, expands collapsed group, highlights & scrolls card.
        var downloadsItem = probeVm.AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
            string.Equals(i.NameKey, "DownloadsRelocationName", StringComparison.OrdinalIgnoreCase));
        if (downloadsItem is null)
        {
            downloadsItem = new UserFolderRelocationItem(
                KnownFolders.Downloads,
                "Downloads",
                "DownloadsRelocationName",
                "DownloadsRelocationDescription"
            );
            probeVm.AddDiskSpaceItem(downloadsItem);
        }
        var gradleItem = probeVm.AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
            string.Equals(i.NameKey, "DeveloperRelocationGradleName", StringComparison.OrdinalIgnoreCase));
        if (gradleItem is null)
        {
            gradleItem = new DeveloperCacheRelocationItem("Gradle");
            probeVm.AddDiskSpaceItem(gradleItem);
        }
        probeVm.RefreshDisplayedDiskSpaceGroups();

        var downloadsRowLive = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, downloadsPath, StringComparison.OrdinalIgnoreCase));
        var userGroup = probeVm.DiskSpaceGroups.FirstOrDefault(g => g.Items.Contains(downloadsItem));
        Check(userGroup is not null, "User folder relocation group missing in probeVm");
        userGroup!.IsExpanded = false;

        var downloadsBorder = FindRowBorder(downloadsRowLive.RowKey);
        var downloadsFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(downloadsBorder, downloadsRowLive)!;
        await layoutProbeAsync();
        await ExecuteMenuItemAsync(downloadsFlyout, DiskTreeMenuActionIds.JumpDedicated);
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Loaded);
        await layoutProbeAsync();

        Check(probeVm.DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup,
            "JumpDedicated(Downloads) should switch to Cleanup & Migration sub-view");
        Check(downloadsItem.IsLocatedHighlight,
            "JumpDedicated(Downloads) should highlight the target relocation card");
        var cleanupItemsControl = probeWindow.FindControl<ItemsControl>("DiskSpaceGroupsItemsControl")!;
        Check(cleanupItemsControl.Items.Contains(downloadsItem),
            "JumpDedicated(Downloads) should expand the target group so the relocation card is visible");
        var dlIdx = cleanupItemsControl.Items.IndexOf(downloadsItem);
        var dlCard = cleanupItemsControl.ContainerFromIndex(dlIdx)?.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("setting-card"));
        Check(dlCard is not null && dlCard.Classes.Contains("located-highlight"),
            "JumpDedicated(Downloads) realized setting-card should have 'located-highlight' class");

        // Switch back to Tree and also verify JumpDedicated for .gradle (developer cache migrator).
        probeVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
        await layoutProbeAsync();
        var gradleRowLive = probeVm.DiskTreeRows.First(r => string.Equals(r.FullPath, gradlePath, StringComparison.OrdinalIgnoreCase));
        var gradleBorder = FindRowBorder(gradleRowLive.RowKey);
        var gradleFlyout = probeWindow.OpenDiskTreeRowContextMenuForProbe(gradleBorder, gradleRowLive)!;
        await layoutProbeAsync();
        await ExecuteMenuItemAsync(gradleFlyout, DiskTreeMenuActionIds.JumpDedicated);
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Loaded);
        await layoutProbeAsync();

        Check(probeVm.DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup,
            "JumpDedicated(.gradle) should switch to Cleanup & Migration sub-view");
        Check(gradleItem.IsLocatedHighlight && !downloadsItem.IsLocatedHighlight,
            "JumpDedicated(.gradle) should move highlight to Gradle relocation card");
        Check(cleanupItemsControl.Items.Contains(gradleItem),
            "JumpDedicated(.gradle) should expose Gradle relocation card in Cleanup view");

        // Verify Game Engines group (independent UE DDC & UE Zen) canonical order, expand-on-jump, and isolated highlighting.
        var ueDdcItem = probeVm.AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
            string.Equals(i.NameKey, "DeveloperRelocationUnrealEngineDdcName", StringComparison.OrdinalIgnoreCase));
        if (ueDdcItem is null)
        {
            ueDdcItem = new DeveloperCacheRelocationItem("UnrealEngineDdc");
            probeVm.AddDiskSpaceItem(ueDdcItem);
        }
        var ueZenItem = probeVm.AllRegisteredDiskSpaceItems.FirstOrDefault(i =>
            string.Equals(i.NameKey, "DeveloperRelocationUnrealEngineZenName", StringComparison.OrdinalIgnoreCase));
        if (ueZenItem is null)
        {
            ueZenItem = new DeveloperCacheRelocationItem("UnrealEngineZen");
            probeVm.AddDiskSpaceItem(ueZenItem);
        }
        probeVm.RefreshDisplayedDiskSpaceGroups();
        var devGroupIdx = probeVm.DiskSpaceGroups.ToList().FindIndex(g => g.NameKey == DiskSpaceRelocationItem.DeveloperRelocationGroup);
        var gameEngineGroupIdx = probeVm.DiskSpaceGroups.ToList().FindIndex(g => g.NameKey == DiskSpaceRelocationItem.GameEngineRelocationGroup);
        Check(devGroupIdx >= 0 && gameEngineGroupIdx > devGroupIdx,
            $"Game Engines group must appear after Developer Relocation group (dev={devGroupIdx}, gameEngine={gameEngineGroupIdx})");
        var gameEngineGroup = probeVm.DiskSpaceGroups[gameEngineGroupIdx];
        Check(gameEngineGroup.Items.Contains(ueDdcItem) && gameEngineGroup.Items.Contains(ueZenItem),
            "Game Engines group must contain both UE DDC and UE Zen items");
        gameEngineGroup.IsExpanded = false;
        probeVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
        await layoutProbeAsync();

        await probeVm.JumpToDedicatedMigratorAsync("DeveloperRelocationUnrealEngineZenName");
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Loaded);
        await layoutProbeAsync();
        Check(probeVm.DiskSpaceSubView == DiskSpaceSubViewMode.Cleanup
            && gameEngineGroup.IsExpanded
            && ueZenItem.IsLocatedHighlight && !ueDdcItem.IsLocatedHighlight && !gradleItem.IsLocatedHighlight
            && cleanupItemsControl.Items.Contains(ueZenItem),
            "JumpToDedicated(UE Zen) should expand Game Engines group and highlight only UE Zen");

        await probeVm.JumpToDedicatedMigratorAsync("DeveloperRelocationUnrealEngineDdcName");
        await Dispatcher.UIThread.InvokeAsync(probeWindow.UpdateLayout, DispatcherPriority.Loaded);
        await layoutProbeAsync();
        Check(ueDdcItem.IsLocatedHighlight && !ueZenItem.IsLocatedHighlight
            && cleanupItemsControl.Items.Contains(ueDdcItem),
            "JumpToDedicated(UE DDC) should highlight only UE DDC");

        // Restore tree mode & verify clean menu close and cleared highlight state.
        probeVm.ClearDiskSpaceItemHighlight();
        Check(!gradleItem.IsLocatedHighlight && !downloadsItem.IsLocatedHighlight
            && !ueDdcItem.IsLocatedHighlight && !ueZenItem.IsLocatedHighlight,
            "ClearDiskSpaceItemHighlight should clear all highlights cleanly");
        probeVm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
        probeWindow.CloseActiveDiskTreeMenu();
        await layoutProbeAsync();
        Check(probeWindow.ActiveDiskTreeMenuFlyout is null, "active context menu must be null after close");
        checks += 2;

        return checks;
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
