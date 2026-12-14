using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;
using JeekWindowsOptimizer.Startup;

namespace JeekWindowsOptimizer.Views;

internal sealed record AiItemContext(string Kind, string Id, int Tab, DisplayGroup? Group, object Item)
{
    public static AiItemContext FromDiskTreeRow(DiskTreeRow row) =>
        new("disktree", row.FullPath, MainViewModel.DiskSpaceTabIndex, null, row);

    public static IEnumerable<AiItemContext> Items(MainViewModel vm)
    {
        foreach (var (groups, kind, tab) in new[] { (vm.OptimizingGroups, "optimization", 0),
                     (vm.AntivirusGroups, "antivirus", 1), (vm.PersonalGroups, "personal", 2) })
            foreach (var g in groups)
            foreach (var i in g.Items)
                yield return new(kind, i.NameKey, tab, g, i);
        foreach (var g in vm.AllDiskSpaceGroups)
        foreach (var i in g.Items.Where(i => i.IsAvailable))
            yield return new(i switch { HibernationDiskSpaceItem => "hibernation",
                DiskSpaceRelocationItem => "relocation", _ => "cleanup" }, i.NameKey, 3, g, i);
        foreach (var g in vm.AllStartupGroups)
        foreach (var i in g.Items)
            yield return new("startup", i.Key, 4, g, i);
        foreach (var g in vm.AllToolGroups)
        foreach (var i in g.Items)
            yield return new("tool", i.NameKey, 5, g, i);
    }

    public JsonObject Snapshot()
    {
        var groupName = Group?.Name ?? Localizer.Get("DiskSpaceTreeMode");
        var result = new JsonObject { ["hasContext"] = true, ["kind"] = Kind, ["id"] = Id, ["group"] = groupName };
        void Common(string title, string? description, string state)
        {
            result["title"] = title;
            result["description"] = description;
            result["state"] = state;
        }
        switch (Item)
        {
            case OptimizationItem o:
                Common(o.Name, o.Description, Localizer.Get(o.IsOptimized ? "Optimized" : "NotOptimized"));
                result["optimized"] = o.IsOptimized;
                result["blocked"] = o.IsPrerequisiteBlocked;
                result["prerequisite"] = o.PrerequisiteWarningText;
                result["requiresReboot"] = o.ShouldReboot;
                result["restartExplorer"] = o.ShouldRestartExplorer;
                result["requiresTamperProtectionOff"] = o.ShouldTurnOffTamperProtection;
                break;
            case StartupItem s:
                Common(s.DisplayName, s.Description, Localizer.Get(s.StatusKey));
                result["enabled"] = s.IsEnabled;
                result["publisher"] = s.Publisher;
                result["signature"] = s.SignerKind.ToString();
                result["path"] = s.ImagePath;
                result["location"] = s.Location;
                result["startType"] = s.ServiceStartMode?.ToString() ?? s.Kind.ToString();
                result["protected"] = !s.CanToggle;
                result["readOnlyReason"] = s.ReadOnlyReasonKey;
                result["decision"] = s.Decision?.ToString();
                break;
            case ToolItem t:
                Common(t.Name, t.Description, Localizer.Get(t.IsAvailable ? "AiAvailable" : "AiMissing"));
                result["command"] = t.Target;
                result["arguments"] = t.Arguments;
                result["executionKind"] = t.ExecutionKind.ToString();
                result["available"] = t.IsAvailable;
                result["runAsAdministrator"] = t.RunAsAdministrator;
                break;
            case DiskSpaceItem d:
                var status = d.State == DiskSpaceItemState.NotScanned ? Localizer.Get("AiNotScanned") : d.StatusText;
                Common(d.Name, d.Description, $"{status} {d.SizeText}".Trim());
                result["sizeBytes"] = d.SizeBytes;
                result["scanState"] = d.State.ToString();
                switch (d)
                {
                    case DiskSpaceRelocationItem r:
                        result["path"] = r.CurrentLocation;
                        result["targetDrive"] = r.SelectedTargetDrive?.Root;
                        result["target"] = r.TargetPreview;
                        result["requiresReboot"] = r.RequiresReboot;
                        break;
                    case HibernationDiskSpaceItem h:
                        result["mode"] = h.Mode;
                        result["state"] = $"{h.ModeText} · {h.SizeText}";
                        result["path"] = Path.Join(DiskSpaceItemManager.SystemDriveRoot, "hiberfil.sys");
                        break;
                    case DiskSpaceCleanupItem c:
                        result["canClean"] = c.CanClean;
                        result["path"] = c switch
                        {
                            FixedDirectoryCleanupItem f => f.DirectoryPath,
                            PnpmStoreCleanupItem p => p.StorePath,
                            TempFilesCleanupItem => string.Join("\n", TempFilesCleanupItem.TempPaths),
                            DeveloperCacheCleanupItem a => string.Join("\n", a.CachePaths),
                            AppCacheCleanupItem a => string.Join("\n", a.CachePaths),
                            BrowserCacheCleanupItem a => string.Join("\n", a.CachePaths),
                            PreviousInstallationCleanupItem => PreviousInstallationCleanupItem.WindowsOldPath,
                            _ => null
                        };
                        break;
                }
                break;
            case DiskTreeRow r:
                Common(r.DisplayName, r.FullPath, $"{r.SizeText} ({r.SharePercentText})");
                result["path"] = r.FullPath;
                result["sizeBytes"] = r.SizeBytes;
                result["isDirectory"] = r.IsDirectoryRow;
                result["isRelocated"] = r.IsRelocatedJunction;
                result["reparseTarget"] = r.ReparseTarget;
                result["guardTier"] = r.GuardTier.ToString();
                result["guardReason"] = r.GuardReasonCode;
                result["route"] = r.RouteKind.ToString();
                result["fileCount"] = r.FileCount;
                result["dirCount"] = r.DirCount;
                break;
        }
        return result;
    }
}

public partial class MainWindow
{
    private AiAssistantService? _assistant;
    internal AiAssistantService Assistant => _assistant ??= new(this, (MainViewModel)DataContext!);
    private Task AssistantClick { get; set; } = Task.CompletedTask;
    private void OpenAssistant(object? sender, RoutedEventArgs e) => AssistantClick = Assistant.OpenAsync();
    private void OpenAiSettings(object? sender, RoutedEventArgs e) => Assistant.OpenSettings();
    private void AskAssistant(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: { } item } &&
            Assistant.Find(item) is { } context)
            AssistantClick = Assistant.OpenAsync(context);
    }

    internal async Task<bool> LocateAsync(AiItemContext target)
    {
        var vm = (MainViewModel)DataContext!;
        vm.SelectedTabIndex = target.Tab;
        if (target.Kind == "disktree")
        {
            vm.DiskSpaceSubView = DiskSpaceSubViewMode.Tree;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show();
            Activate();
            await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded);
            return vm.NavigateToDiskTreePathCore(target.Id, expandTarget: false);
        }
        if (target.Tab == MainViewModel.DiskSpaceTabIndex)
            vm.DiskSpaceSubView = DiskSpaceSubViewMode.Cleanup;
        vm.SearchText = "";
        if (target.Item is OptimizationItem { IsOptimized: true }) vm.ShowOnlyNotOptimized = false;
        if (target.Item is StartupItem s)
        {
            if (s.SignerKind == StartupSignerKind.Windows) vm.ShowWindowsStartupEntries = true;
            if (s.SignerKind == StartupSignerKind.Microsoft) vm.HideMicrosoftStartupEntries = false;
            if (!s.IsPending) vm.ShowOnlyPendingStartupItems = false;
        }
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        var scroll = target.Tab switch
        {
            3 => DiskSpaceContentScrollViewer, 4 => StartupContentScrollViewer,
            5 => ToolsContentScrollViewer, _ => OptimizationContentScrollViewer
        };
        var list = GroupsItemsControlFor(scroll)!;
        await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded);
        var group = target.Group is null ? null : list.Items.OfType<DisplayGroup>().FirstOrDefault(g => g.NameKey == target.Group.NameKey);
        if (group == null) return false;
        group.IsExpanded = true;
        var version = ++_scrollRequestVersion;
        ClearNavigationPadding(list, force: true);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Dispatcher.UIThread.InvokeAsync(UpdateLayout, DispatcherPriority.Loaded);
            if (version != _scrollRequestVersion || vm.SelectedTabIndex != target.Tab) return false;
            var row = list.Items.FirstOrDefault(x => x == target.Item ||
                x is ToolPairRow pair && (pair.Left == target.Item || pair.Right == target.Item));
            if (row == null) continue;
            var index = list.Items.IndexOf(row);
            ScrollVirtualizedGroupToTop(list, scroll, index, pad: false);
            if (list.ContainerFromIndex(index) is Control { IsEffectivelyVisible: true } card &&
                card.TranslatePoint(default, scroll) is { } point && point.Y >= -1 &&
                point.Y < scroll.Viewport.Height && card.Bounds.Height > 0)
            {
                vm.SyncGroupNavigationToScroll(group);
                return true;
            }
        }
        return false;
    }
}
