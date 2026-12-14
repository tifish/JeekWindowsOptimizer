using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal static class DiskTreeMenuActionIds
{
    public const string ToggleExpand = "toggle_expand";
    public const string JumpParent = "jump_parent";
    public const string JumpDedicated = "jump_dedicated";
    public const string LocateInTree = "locate_in_tree";
    public const string Relocate = "relocate";
    public const string Restore = "restore";
    public const string Retarget = "retarget";
    public const string Delete = "delete";
    public const string OpenExplorer = "open_explorer";
    public const string OpenTarget = "open_target";
    public const string OpenSource = "open_source";
    public const string CopyPath = "copy_path";
    public const string CopyTargetPath = "copy_target_path";
    public const string Rescan = "rescan";
    public const string AskAi = "ask_ai";
}

internal interface IDiskTreeCommandHost
{
    string DriveLetter { get; }
    bool IsDiskTreeScanning { get; }
    bool HasDiskTreeData { get; }

    IAsyncRelayCommand<DiskTreeRow> ToggleDiskTreeRowCommand { get; }
    IRelayCommand<DiskTreeRow> JumpToParentDiskTreeRowCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> JumpToDedicatedDiskTreeRowCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> RelocateDiskTreeRowCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> RestoreDiskTreeRowCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> RetargetDiskTreeRowCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> DeleteDiskTreeRowCommand { get; }
    IRelayCommand<DiskTreeRow> OpenDiskTreePathInExplorerCommand { get; }
    IRelayCommand<DiskTreeRow> OpenDiskTreeTargetInExplorerCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> CopyDiskTreePathCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> CopyDiskTreeTargetPathCommand { get; }
    IAsyncRelayCommand<DiskTreeRow> RescanDiskTreeRowCommand { get; }
    IRelayCommand<DiskTreeRow> AskAiForDiskTreeRowCommand { get; }

    IRelayCommand<DiskTreeRelocatedEntry> LocateRelocatedEntryInTreeCommand { get; }
    IAsyncRelayCommand<DiskTreeRelocatedEntry> RestoreRelocatedEntryCommand { get; }
    IRelayCommand<DiskTreeRelocatedEntry> OpenRelocatedEntryTargetInExplorerCommand { get; }
    IRelayCommand<DiskTreeRelocatedEntry> OpenRelocatedEntrySourceInExplorerCommand { get; }
    IAsyncRelayCommand<DiskTreeRelocatedEntry> CopyRelocatedEntryTargetPathCommand { get; }
}

/// <summary>
///     Shared AOT-safe Fluent 2 menu builder for Space Analysis directory tree rows
///     (both right-click context menus and the inline '...' overflow button) and
///     sidebar relocated directory entries.
/// </summary>
internal static class DiskTreeContextMenuBuilder
{
    public static MenuFlyout BuildRowMenu(
        DiskTreeRow row,
        IDiskTreeCommandHost host,
        Control? resourceHost = null,
        PlacementMode placement = PlacementMode.Pointer
    )
    {
        var flyout = new MenuFlyout { Placement = placement };
        PopulateRowMenu(flyout, row, host, resourceHost);
        return flyout;
    }

    public static void PopulateRowMenu(
        MenuFlyout flyout,
        DiskTreeRow row,
        IDiskTreeCommandHost host,
        Control? resourceHost = null
    )
    {
        flyout.Items.Clear();

        // Group 1: In-tree navigation & jump
        var navGroup = new List<MenuItem>(3);
        if (row.CanExpand)
        {
            navGroup.Add(CreateItem(
                DiskTreeMenuActionIds.ToggleExpand,
                Localizer.Get(row.IsExpanded ? "DiskTreeMenuCollapse" : "DiskTreeMenuExpand"),
                CreateGlyphIcon(row.IsExpanded ? "\uE70E" : "\uE70D"),
                host.ToggleDiskTreeRowCommand,
                row
            ));
        }

        if (row.CanJumpToParent)
        {
            navGroup.Add(CreateItem(
                DiskTreeMenuActionIds.JumpParent,
                Localizer.Get("DiskTreeMenuJumpToParent"),
                CreateGlyphIcon("\uE74A"),
                host.JumpToParentDiskTreeRowCommand,
                row
            ));
        }

        if (row.HasDedicatedMigrator)
        {
            navGroup.Add(CreateItem(
                DiskTreeMenuActionIds.JumpDedicated,
                Localizer.Get("DiskTreeMenuJumpToDedicatedMigrator"),
                CreateGlyphIcon("\uE8A7"),
                host.JumpToDedicatedDiskTreeRowCommand,
                row,
                tooltip: row.StatusTooltip
            ));
        }

        // Group 2: Relocate / restore / retarget / permanent delete
        var opsGroup = new List<MenuItem>(3);
        if (row.ShowRelocateButton)
        {
            opsGroup.Add(CreateItem(
                DiskTreeMenuActionIds.Relocate,
                Localizer.Get("DiskTreeMenuRelocate"),
                CreateGlyphIcon("\uE8DE"),
                host.RelocateDiskTreeRowCommand,
                row,
                isEnabled: row.CanRelocate,
                tooltip: row.RelocateTooltip
            ));
        }

        if (row.ShowRestoreButton)
        {
            opsGroup.Add(CreateItem(
                DiskTreeMenuActionIds.Restore,
                DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeMenuRestore"), host.DriveLetter),
                CreateGlyphIcon("\uE7A7"),
                host.RestoreDiskTreeRowCommand,
                row,
                isEnabled: row.CanRestore,
                tooltip: row.RestoreTooltip
            ));
        }

        if (row.ShowRetargetButton)
        {
            opsGroup.Add(CreateItem(
                DiskTreeMenuActionIds.Retarget,
                Localizer.Get("DiskTreeMenuRetarget"),
                CreateGlyphIcon("\uE8DE"),
                host.RetargetDiskTreeRowCommand,
                row,
                isEnabled: row.CanRetarget,
                tooltip: row.RetargetTooltip
            ));
        }

        if (row.ShowDeleteButton)
        {
            opsGroup.Add(CreateItem(
                DiskTreeMenuActionIds.Delete,
                Localizer.Get("DiskTreeMenuDeletePermanent"),
                CreateGlyphIcon("\uE74D"),
                host.DeleteDiskTreeRowCommand,
                row,
                isEnabled: row.CanDelete,
                tooltip: row.DeleteTooltip,
                cssClass: "menu-danger"
            ));
        }

        // Group 3: External Explorer open & path copy
        var externalGroup = new List<MenuItem>(4);
        externalGroup.Add(CreateItem(
            DiskTreeMenuActionIds.OpenExplorer,
            Localizer.Get("DiskTreeMenuOpenInExplorer"),
            CreateGlyphIcon("\uE838"),
            host.OpenDiskTreePathInExplorerCommand,
            row,
            isEnabled: !string.IsNullOrWhiteSpace(row.FullPath)
        ));

        if (row.HasRelocatedTarget)
        {
            externalGroup.Add(CreateItem(
                DiskTreeMenuActionIds.OpenTarget,
                Localizer.Get("DiskTreeMenuOpenTargetLocation"),
                CreateGlyphIcon("\uE8A7"),
                host.OpenDiskTreeTargetInExplorerCommand,
                row
            ));
        }

        externalGroup.Add(CreateItem(
            DiskTreeMenuActionIds.CopyPath,
            Localizer.Get("DiskTreeMenuCopyPath"),
            CreateGlyphIcon("\uE8C8"),
            host.CopyDiskTreePathCommand,
            row,
            isEnabled: !string.IsNullOrWhiteSpace(row.FullPath)
        ));

        if (row.HasRelocatedTarget)
        {
            externalGroup.Add(CreateItem(
                DiskTreeMenuActionIds.CopyTargetPath,
                Localizer.Get("DiskTreeMenuCopyTargetPath"),
                CreateGlyphIcon("\uE71B"),
                host.CopyDiskTreeTargetPathCommand,
                row
            ));
        }

        // Group 4: Rescan & Ask AI
        var utilityGroup = new List<MenuItem>(2);
        if (row.CanRescanSubtree)
        {
            utilityGroup.Add(CreateItem(
                DiskTreeMenuActionIds.Rescan,
                Localizer.Get("DiskTreeMenuRescanFolder"),
                CreateGlyphIcon("\uE72C"),
                host.RescanDiskTreeRowCommand,
                row,
                isEnabled: !host.IsDiskTreeScanning
            ));
        }

        if (!row.IsBucketRow)
        {
            utilityGroup.Add(CreateItem(
                DiskTreeMenuActionIds.AskAi,
                Localizer.Get("AiAsk"),
                CreateAiIcon(resourceHost),
                host.AskAiForDiskTreeRowCommand,
                row,
                cssClass: "menu-ai"
            ));
        }

        AppendGroup(flyout.Items, navGroup);
        AppendGroup(flyout.Items, opsGroup);
        AppendGroup(flyout.Items, externalGroup);
        AppendGroup(flyout.Items, utilityGroup);
    }

    public static MenuFlyout BuildRelocatedEntryMenu(
        DiskTreeRelocatedEntry entry,
        IDiskTreeCommandHost host,
        PlacementMode placement = PlacementMode.Pointer
    )
    {
        var flyout = new MenuFlyout { Placement = placement };
        PopulateRelocatedEntryMenu(flyout, entry, host);
        return flyout;
    }

    public static void PopulateRelocatedEntryMenu(
        MenuFlyout flyout,
        DiskTreeRelocatedEntry entry,
        IDiskTreeCommandHost host
    )
    {
        flyout.Items.Clear();

        var navGroup = new List<MenuItem>(1)
        {
            CreateItem(
                DiskTreeMenuActionIds.LocateInTree,
                Localizer.Get("DiskTreeMenuLocateInTree"),
                CreateGlyphIcon("\uE721"),
                host.LocateRelocatedEntryInTreeCommand,
                entry,
                isEnabled: host.HasDiskTreeData
            ),
        };

        var opsGroup = new List<MenuItem>(1)
        {
            CreateItem(
                DiskTreeMenuActionIds.Restore,
                DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeMenuRestore"), host.DriveLetter),
                CreateGlyphIcon("\uE7A7"),
                host.RestoreRelocatedEntryCommand,
                entry,
                isEnabled: entry.CanRestore
            ),
        };

        var externalGroup = new List<MenuItem>(3)
        {
            CreateItem(
                DiskTreeMenuActionIds.OpenTarget,
                Localizer.Get("DiskTreeMenuOpenTargetLocation"),
                CreateGlyphIcon("\uE838"),
                host.OpenRelocatedEntryTargetInExplorerCommand,
                entry,
                isEnabled: !string.IsNullOrWhiteSpace(entry.TargetPath)
            ),
            CreateItem(
                DiskTreeMenuActionIds.OpenSource,
                DiskSpaceItemManager.FormatWithDrive(Localizer.Get("DiskTreeMenuOpenSourceLocation"), host.DriveLetter),
                CreateGlyphIcon("\uE8B7"),
                host.OpenRelocatedEntrySourceInExplorerCommand,
                entry,
                isEnabled: !string.IsNullOrWhiteSpace(entry.SourcePath)
            ),
            CreateItem(
                DiskTreeMenuActionIds.CopyTargetPath,
                Localizer.Get("DiskTreeMenuCopyTargetPath"),
                CreateGlyphIcon("\uE8C8"),
                host.CopyRelocatedEntryTargetPathCommand,
                entry,
                isEnabled: !string.IsNullOrWhiteSpace(entry.TargetPath)
            ),
        };

        AppendGroup(flyout.Items, navGroup);
        AppendGroup(flyout.Items, opsGroup);
        AppendGroup(flyout.Items, externalGroup);
    }

    private static void AppendGroup(ItemCollection target, List<MenuItem> group)
    {
        if (group.Count == 0)
            return;

        if (target.Count > 0)
            target.Add(new Separator());

        foreach (var item in group)
            target.Add(item);
    }

    private static MenuItem CreateItem(
        string actionId,
        string header,
        Control icon,
        ICommand command,
        object commandParameter,
        bool isEnabled = true,
        string? tooltip = null,
        string? cssClass = null
    )
    {
        var item = new MenuItem
        {
            Tag = actionId,
            Header = header,
            Icon = icon,
            Command = isEnabled ? command : null,
            CommandParameter = isEnabled ? commandParameter : null,
            IsEnabled = isEnabled,
        };

        if (!string.IsNullOrEmpty(cssClass))
            item.Classes.Add(cssClass);

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            ToolTip.SetTip(item, tooltip);
            ToolTip.SetShowOnDisabled(item, true);
        }

        return item;
    }

    private static TextBlock CreateGlyphIcon(string glyph)
    {
        var tb = new TextBlock
        {
            Text = glyph,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        tb.Classes.Add("glyph");
        return tb;
    }

    private static Control CreateAiIcon(Control? resourceHost)
    {
        if (resourceHost is not null
            && resourceHost.TryFindResource("AiSparkle", resourceHost.ActualThemeVariant, out var res)
            && res is Geometry geometry)
        {
            return new PathIcon
            {
                Data = geometry,
                Width = 13,
                Height = 13,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }

        return CreateGlyphIcon("\uE945");
    }
}
