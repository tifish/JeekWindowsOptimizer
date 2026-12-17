using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekWindowsOptimizer.Startup;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// App-specific configuration over the generic <see cref="McpHost" /> in
/// JeekTools: '#Name' visual-tree lookup, Avalonia UI tools (visual_tree,
/// screenshot, select_tab), and AOT-safe optimization/disk/startup tools and
/// regression probes. Agents reach it through the repo-root
/// <c>JeekWindowsOptimizerDebugMcp.cmd</c> (Debug) or the fixed per-user
/// adapter, which forwards stdio to this instance's named pipe — Debug pipe
/// names carry the worktree's instance id, so parallel Debug builds never
/// answer for each other and there is no port to collide over.
/// </summary>
internal static class DebugMcpServer
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DebugMcpServer));

    private static readonly McpHost Host = CreateHost();

    internal static bool IsListening => Host.PipeName.Length > 0;

    public static void Start()
    {
        Host.Start();
        if (Host.PipeName.Length > 0)
            Log.ZLogInformation($@"MCP listening on \\.\pipe\{Host.PipeName}");
    }

    public static void Stop()
    {
        Host.Stop();
    }

    private static McpHost CreateHost()
    {
        var host = new McpHost(new McpHostOptions
        {
            ServerName = "jeek-windows-optimizer",
            ServerTitle = "JeekWindowsOptimizer MCP Server",
            GetVersion = () => $"{AutoUpdate.GetLocalCommitCount()}",
            Enabled = true,
            PipeName = McpPipeNames.ForCurrentBuild(AppPaths.ProgramDir),
            DefaultPort = 0,
            UiInvoker = func => Dispatcher.UIThread.InvokeAsync(func).GetTask()
                .WaitAsync(TimeSpan.FromSeconds(15)),
            Describe = BuildDescribeText,
            ToolListProvider = DebugMcpContract.BuildToolList,
        });

        foreach (var name in new[]
                 {
                     "ai_open_settings", "ai_close_settings", "ai_status", "ai_list_agents", "ai_open", "ai_close", "ai_stop", "ai_prepare_question",
                     "ai_entry_probe", "ai_config_probe", "ai_workspace_probe", "ai_session_probe", "assistant_get_context", "assistant_locate_item"
                 })
            host.AddTool(name, async args =>
            {
                var task = await OnUiAsync(() => RequireMainWindow().Assistant.InvokeAsync(name, args));
                var result = await task;
                return ToolText(result.ToJsonString(), result.ContainsKey("error") || result["pass"]?.GetValue<bool>() == false);
            });
        host.AddTool("visual_tree", VisualTreeAsync);
        host.AddTool("screenshot", ScreenshotAsync);
        host.AddTool("select_tab", async args =>
        {
            var index = args["index"]?.GetValue<int>() ?? -1;
            if (index is < 0 or > 5)
                return ToolText("'index' must be 0-5.", isError: true);
            var selected = await OnUiAsync(() =>
            {
                RequireMainVm().SelectedTabIndex = index;
                return RequireMainVm().SelectedTabIndex;
            });
            return ToolText($"selectedTab={selected}");
        });
        host.AddTool("defender_status", DefenderStatusAsync);
        host.AddTool("defender_tamper_probe", async _ =>
        {
            var task = await OnUiAsync(() => DefenderTamperProbe.RunAsync(RequireMainVm()));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("optimization_items", OptimizationItemsAsync);
        host.AddTool("optimization_groups_probe", async _ =>
        {
            var text = await OnUiAsync(VerifyOptimizationGroups);
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("catalog_reload_probe", async _ =>
        {
            var task = await OnUiAsync(VerifyCatalogReloadAsync);
            return ToolText(await task);
        });
        host.AddTool("optimization_init_timings", OptimizationInitTimingsAsync);
        host.AddTool("optimization_refresh", async _ =>
        {
            var task = await OnUiAsync(() =>
            {
                var command = RequireMainVm().RefreshOptimizationItemStatesCommand;
                return command.CanExecute(null) ? command.ExecuteAsync(null) : null;
            });
            if (task is null)
                return ToolText("busy/unavailable: wait for the current operation and select an optimization tab.");
            await task;
            return ToolText(await OnUiAsync(() => RequireMainVm().StatusMessage));
        });
        host.AddTool("tool_items", ToolItemsAsync);
        host.AddTool("store_package_probe", async args =>
            ToolText(await MicrosoftStore.Describe(
                args["name"]?.GetValue<string>()
                    ?? throw new ArgumentException("name is required"))));
        host.AddTool("time_sync_status", TimeSyncStatusAsync);
        host.AddTool("hardware_power_status", async _ =>
        {
            var task = await OnUiAsync(() => HardwarePowerProbe.DescribeStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("hardware_power_probe", async args =>
        {
            var includeLive = args["include_live_power_plan_toggle"]?.GetValue<bool>() ?? false;
            var task = await OnUiAsync(() => HardwarePowerProbe.RunProbeAsync(RequireMainVm(), includeLive));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("vbs_status", async _ =>
        {
            var task = await OnUiAsync(() => VbsProbe.DescribeStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("vbs_probe", async _ =>
        {
            var task = await OnUiAsync(() => VbsProbe.RunProbeAsync(RequireMainVm()));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("ntfs_optimization_status", async _ =>
        {
            var task = await OnUiAsync(() => NtfsOptimizationProbe.DescribeStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("ntfs_optimization_probe", async args =>
        {
            var includeLive = args["include_live_toggle"]?.GetValue<bool>() ?? false;
            var task = await OnUiAsync(() => NtfsOptimizationProbe.RunProbeAsync(RequireMainVm(), includeLive));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("network_performance_status", async _ =>
        {
            var task = await OnUiAsync(() => NetworkAndPerformanceProbe.DescribeStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("network_performance_probe", async args =>
        {
            var includeLive = args["include_live_toggle"]?.GetValue<bool>() ?? false;
            var includeLiveNic = args["include_live_nic_toggle"]?.GetValue<bool>() ?? false;
            var task = await OnUiAsync(() =>
                NetworkAndPerformanceProbe.RunProbeAsync(RequireMainVm(), includeLive, includeLiveNic)
            );
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("service_probe", ServiceProbeAsync);
        host.AddTool("service_item_probe", ServiceItemProbeAsync);
        host.AddTool("service_delete", ServiceDeleteAsync);
        host.AddTool("driver_remove_probe", DriverRemoveProbeAsync);
        host.AddTool("das_edr_status", async _ =>
        {
            var task = await OnUiAsync(() => DasEdrProbe.RunStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("das_edr_probe", async _ =>
        {
            var task = await OnUiAsync(() => DasEdrProbe.RunProbeAsync(RequireMainVm()));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("yuntian_edr_status", async _ =>
        {
            var task = await OnUiAsync(() => YunTianEdrProbe.RunStatusAsync(RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("yuntian_edr_probe", async _ =>
        {
            var task = await OnUiAsync(() => YunTianEdrProbe.RunProbeAsync(RequireMainVm()));
            var text = await task;
            return ToolText(text, isError: !text.Contains("RESULT: PASS", StringComparison.Ordinal));
        });
        host.AddTool("group_navigation_probe", async _ =>
        {
            var task = await OnUiAsync(() => GroupNavigationProbe.RunAsync(
                RequireMainWindow(), RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("ui_layout_probe", async _ =>
        {
            var task = await OnUiAsync(() => UiLayoutProbe.RunAsync(
                RequireMainWindow(), RequireMainVm()));
            return ToolText(await task);
        });
        host.AddTool("disk_space_items", _ => DiskSpaceItemsAsync());
        host.AddTool("virtual_disk_migration_probe", async _ =>
            ToolText(await VirtualDiskMigrationProbe.RunAsync()));
        host.AddTool("wsl_native_migration_probe", async _ =>
            ToolText(await VirtualDiskMigrationProbe.RunNativeWslAsync()));
        host.AddTool("developer_cache_migration_probe", async _ =>
            ToolText(await DeveloperCacheMigrationProbe.RunAsync()));
        host.AddTool("disk_space_tree_scan", DiskSpaceTreeScanAsync);
        host.AddTool("disk_space_tree_list", DiskSpaceTreeListAsync);
        host.AddTool("disk_space_tree_plan", DiskSpaceTreePlanAsync);
        host.AddTool("directory_relocation_probe", async args =>
        {
            var text = await DirectoryRelocationProbe.RunAsync(args["scenario"]?.GetValue<string>() ?? "all");
            return ToolText(text, isError: !text.StartsWith("ALL PASSED", StringComparison.Ordinal));
        });
        host.AddTool("disk_space_tree_action", DiskSpaceTreeActionAsync);
        host.AddTool("disk_space_select_subview", DiskSpaceSelectSubViewAsync);
        host.AddTool("disk_space_tree_switch_timings", DiskSpaceTreeSwitchTimingsAsync);
        host.AddTool("disk_space_tree_drives", _ => DiskSpaceTreeDrivesAsync());
        host.AddTool("disk_space_tree_open_drive", DiskSpaceTreeOpenDriveAsync);
        host.AddTool("disk_space_tree_windows", DiskSpaceTreeWindowsAsync);
        host.AddTool("disk_space_tree_window_interact", DiskSpaceTreeWindowInteractAsync);
        host.AddTool("disk_space_tree_close_window", DiskSpaceTreeCloseWindowAsync);
        host.AddTool("disk_space_tree_ui_probe", async _ =>
        {
            var text = await await OnUiAsync(() => DiskSpaceTreeUiProbe.RunAsync(RequireMainWindow(), RequireMainVm()));
            return ToolText(text, isError: !text.StartsWith("PASS", StringComparison.Ordinal));
        });
        host.AddTool("disk_space_tree_preview", DiskSpaceTreePreviewAsync);
        static async Task<string> QueueProbeAsync(string scenario) =>
            scenario switch
            {
                "queue" => await await OnUiAsync(() => DiskSpaceOperationQueueProbe.RunAsync(RequireMainVm())),
                "pause" => await await OnUiAsync(() => DiskSpaceOperationQueueProbe.RunPauseAsync(
                    RequireMainWindow(), RequireMainVm())),
                "progress" => await await OnUiAsync(() => DiskSpaceOperationQueueProbe.RunProgressAsync(
                    RequireMainWindow(), RequireMainVm())),
                "scroll_state" => await OnUiAsync(() => GroupNavigationProbe.DiskScrollState(RequireMainWindow(), RequireMainVm())),
                "scroll_restore" => await await OnUiAsync(() => GroupNavigationProbe.VerifyDiskRestoreAsync(
                    RequireMainWindow(), RequireMainVm())),
                "exit_guard" => await await OnUiAsync(() => DiskSpaceOperationQueueProbe.RunExitGuardAsync(
                    RequireDesktop(), RequireMainWindow(), RequireMainVm())),
                _ => throw new ArgumentException("Unknown queue scenario."),
            };

        host.AddTool("list_virtualization_probe", async _ =>
            ToolText(await await OnUiAsync(ListVirtualizationProbe.RunAsync)));
        host.AddTool("disk_space_operation_queue_probe", async args =>
            ToolText(await QueueProbeAsync(args["scenario"]?.GetValue<string>() ?? "queue")));
        host.AddTool("disk_space_cleanup_probe", async args =>
        {
            var scenario = args["scenario"]?.GetValue<string>() ?? "accuracy";
            var text = scenario switch
            {
                "queue" or "pause" or "progress" or "exit_guard" => await QueueProbeAsync(scenario),
                "large_size" => await await OnUiAsync(() => DiskSpaceCleanupProbe.LargeSizeHighlightAsync(
                    RequireMainWindow(), RequireMainVm())),
                "confirm_dialog" => await await OnUiAsync(() => DiskSpaceCleanConfirmProbe.RunAsync(
                    RequireDesktop(), RequireMainWindow(), RequireMainVm())),
                "move_confirm_dialog" => await await OnUiAsync(() => DiskSpaceMoveConfirmProbe.RunAsync(
                    RequireDesktop(), RequireMainWindow(), RequireMainVm())),
                _ => await DiskSpaceCleanupProbe.RunAsync(scenario),
            };
            return ToolText(text);
        });
        host.AddTool("disk_space_clean_confirm_preview", DiskSpaceCleanConfirmPreviewAsync);
        host.AddTool("disk_space_move_confirm_preview", DiskSpaceMoveConfirmPreviewAsync);
        host.AddTool("disk_space_cleanup_control", DiskSpaceCleanupControlAsync);
        host.AddTool("startup_items", StartupItemsAsync);
        host.AddTool("startup_scan", StartupScanAsync);
        host.AddTool("startup_decide", StartupDecideAsync);
        host.AddTool("startup_delete", StartupDeleteAsync);
        host.AddTool("startup_run_once_and_delete", StartupRunOnceAndDeleteAsync);
        host.AddTool("startup_details_probe", async _ =>
        {
            var task = await OnUiAsync(StartupDetailsProbe.RunAsync);
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_driver_probe", async _ =>
        {
            var text = await Task.Run(StartupDeleteProbe.RunDriverChecks);
            return ToolText(text, isError: text.Contains("FAIL", StringComparison.Ordinal));
        });
        host.AddTool("startup_delete_probe", async _ =>
        {
            var task = await OnUiAsync(StartupDeleteProbe.RunAsync);
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_clean_missing_probe", async _ =>
        {
            var task = await OnUiAsync(StartupCleanMissingProbe.RunAsync);
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_enforce", StartupEnforceAsync);
        host.AddTool("startup_baseline", StartupBaselineAsync);
        host.AddTool("startup_ledger", StartupLedgerAsync);
        host.AddTool("startup_auto_apply_probe", async _ =>
        {
            var task = await OnUiAsync(StartupAutoApplyProbe.RunAsync);
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_service_probe", async args =>
        {
            var task = await OnUiAsync(() => StartupServiceProbe.RunAsync(
                RequireMainVm(), args["name"]?.GetValue<string>() ?? "W32Time"));
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_ledger_probe", async args =>
        {
            var text = await StartupLedgerProbe.RunAsync(
                args["scenario"]?.GetValue<string>() ?? "all");
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("startup_virtualization_probe", async _ =>
        {
            var task = await OnUiAsync(() => StartupVirtualizationProbe.RunAsync(
                RequireMainWindow(), RequireMainVm()));
            var text = await task;
            return ToolText(text, isError: !text.TrimEnd().EndsWith("All checks passed.", StringComparison.Ordinal));
        });
        host.AddTool("disk_space_scan", DiskSpaceScanAsync);
        host.AddTool("disk_space_clean", DiskSpaceCleanAsync);
        host.AddTool("disk_space_enqueue", DiskSpaceEnqueueAsync);
        host.AddTool("disk_space_relocation_check", DiskSpaceRelocationCheckAsync);
        host.AddTool("disk_space_relocate", DiskSpaceRelocateAsync);
        host.AddTool("disk_space_restore_default", DiskSpaceRestoreDefaultAsync);
        host.AddTool("disk_space_move_checked", DiskSpaceMoveCheckedAsync);
        host.AddTool("user_folder_redirect_probe", async args =>
        {
            var text = await UserFolderRedirectProbe.RunAsync(
                args["scenario"]?.GetValue<string>() ?? "all",
                args["target_root"]?.GetValue<string>());
            return ToolText(text, isError: !text.StartsWith("ALL PASSED", StringComparison.Ordinal));
        });
        host.AddTool("auto_update_probe", async _ => ToolText(await AutoUpdateProbe.RunAsync()));
        host.AddTool("storage_move_probe", async _ =>
        {
            var probe = await OnUiAsync(() => StorageMoveProbe.RunAsync(RequireDesktop()));
            return ToolText(await probe);
        });
        return host;
    }

    private static Task<T> OnUiAsync<T>(Func<T> func) => Host.OnUiAsync(func);

    private static JsonObject ToolText(string text, bool isError = false) =>
        McpHost.ToolText(text, isError);

    #region Roots

    private static IClassicDesktopStyleApplicationLifetime? Desktop =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    private static Visual ResolveVisualRoot(string path)
    {
        var window = Desktop?.MainWindow
            ?? throw new InvalidOperationException("MainWindow is not created yet.");

        var trimmed = path.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Equals("MainWindow", StringComparison.OrdinalIgnoreCase))
            return window;

        var hashIndex = trimmed.IndexOf('#');
        if (hashIndex >= 0)
        {
            var controlName = trimmed[(hashIndex + 1)..];
            return FindDescendantByName(window, controlName)
                ?? throw new InvalidOperationException($"Named visual '#{controlName}' not found.");
        }

        throw new InvalidOperationException(
            $"Unsupported visual path '{path}'. Use 'MainWindow' or '#ControlName'.");
    }

    private static Visual? FindDescendantByName(Visual root, string name)
    {
        var queue = new Queue<Visual>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var visual = queue.Dequeue();
            if (visual is StyledElement styled && styled.Name == name)
                return visual;
            foreach (var child in visual.GetVisualChildren())
                queue.Enqueue(child);
        }

        return null;
    }

    #endregion

    #region Describe

    private static async Task<string> VerifyCatalogReloadAsync()
    {
        async Task<string[]> LoadKeys()
        {
            await Task.WhenAll(DriverItemManager.Load(), RegistryItemManager.Load(), MicrosoftStoreItemManager.Load(),
                ScheduledTaskItemManager.Load(), ServiceItemManager.Load(), ToolItemManager.Load());
            return [.. DriverItemManager.Items.Select(i => i.NameKey), .. RegistryItemManager.Items.Select(i => i.NameKey),
                .. MicrosoftStoreItemManager.Items.Select(i => i.NameKey), .. ScheduledTaskItemManager.Items.Select(i => i.NameKey),
                .. ServiceItemManager.Items.Select(i => i.NameKey), .. ToolItemManager.Items.Select(i => i.NameKey)];
        }
        var first = await LoadKeys();
        var second = await LoadKeys();
        DiskSpaceCleanupProbe.Require(first.Length > 0 && first.SequenceEqual(second), "catalog reload is idempotent");
        return $"PASS catalog: {first.Length} entries after each reload";
    }

    private static string BuildDescribeText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(
            $"JeekWindowsOptimizer MCP server (build {AutoUpdate.GetLocalCommitCount()}).");
        sb.AppendLine($"ProcessId: {Environment.ProcessId}");
        sb.AppendLine($"ExecutablePath: {Environment.ProcessPath}");
        sb.AppendLine($"ProgramDir: {AppPaths.ProgramDir}");
        sb.AppendLine($"RuntimeDir: {AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)}");
        sb.AppendLine($@"Pipe: \\.\pipe\{Host.PipeName}");
        using var currentProcess = Process.GetCurrentProcess();
        var uptime = DateTime.Now - currentProcess.StartTime;
        var uptimeText = uptime.TotalDays >= 1
            ? $"{(int)uptime.TotalDays}d {uptime:hh\\:mm\\:ss}"
            : $"{uptime:hh\\:mm\\:ss}";
        sb.AppendLine($"Process uptime: {uptimeText}.");
        sb.AppendLine($"Log file: {LogManager.CurrentRollingLogFile}");
        sb.AppendLine();

        if (Desktop is not { } desktop)
        {
            sb.AppendLine("No desktop lifetime yet.");
        }
        else
        {
            sb.AppendLine($"Windows ({desktop.Windows.Count}):");
            foreach (var window in desktop.Windows)
            {
                sb.AppendLine(
                    $"- {window.GetType().Name} \"{window.Title}\" Visible={window.IsVisible} "
                    + $"State={window.WindowState} ClientSize={window.ClientSize} "
                    + $"DataContext={window.DataContext?.GetType().Name ?? "null"}");
            }
        }

        return sb.ToString();
    }

    #endregion

    #region Avalonia tools

    private const int MaxVisualNodes = 2000;

    private static async Task<JsonObject> VisualTreeAsync(JsonObject args)
    {
        var path = args["path"]?.GetValue<string>() ?? "MainWindow";
        var maxDepth = Math.Max(1, args["max_depth"]?.GetValue<int>() ?? 12);

        var text = await OnUiAsync(() =>
        {
            var root = ResolveVisualRoot(path);

            var sb = new StringBuilder();
            var count = 0;
            AppendVisual(sb, root, 0, maxDepth, null, ref count);
            if (count >= MaxVisualNodes)
                sb.AppendLine($"… truncated at {MaxVisualNodes} nodes.");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static void AppendVisual(
        StringBuilder sb, Visual visual, int depth, int maxDepth, object? parentDataContext, ref int count)
    {
        if (count >= MaxVisualNodes)
            return;
        count++;

        sb.Append(' ', depth * 2).Append(visual.GetType().Name);

        var dataContext = parentDataContext;
        if (visual is StyledElement styled)
        {
            if (!string.IsNullOrEmpty(styled.Name))
                sb.Append(" #").Append(styled.Name);
            var classes = string.Join(' ', styled.Classes);
            if (classes.Length > 0)
                sb.Append(" (").Append(classes).Append(')');
            dataContext = styled.DataContext;
            if (dataContext != null && !ReferenceEquals(dataContext, parentDataContext))
                sb.Append(" DataContext=").Append(dataContext.GetType().Name);
        }

        var bounds = visual.Bounds;
        sb.Append($" [{bounds.X:0},{bounds.Y:0} {bounds.Width:0}x{bounds.Height:0}]");
        if (!visual.IsVisible)
            sb.Append(" HIDDEN");

        switch (visual)
        {
            case TextBlock { Text.Length: > 0 } textBlock:
                sb.Append($" Text=\"{McpHost.Truncate(textBlock.Text, 80)}\"");
                break;
            case TextBox { Text.Length: > 0 } textBox:
                sb.Append($" Text=\"{McpHost.Truncate(textBox.Text, 80)}\"");
                break;
        }

        sb.AppendLine();

        if (depth >= maxDepth)
        {
            if (visual.GetVisualChildren().Any())
                sb.Append(' ', (depth + 1) * 2).AppendLine("…");
            return;
        }

        foreach (var child in visual.GetVisualChildren())
            AppendVisual(sb, child, depth + 1, maxDepth, dataContext, ref count);
    }

    private static Control? VisibleCardAt(Window window, int index)
    {
        var viewer = window.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(v => v.IsEffectivelyVisible && v.Name is "OptimizationContentScrollViewer"
                or "DiskSpaceContentScrollViewer" or "StartupContentScrollViewer" or "ToolsContentScrollViewer");
        if (viewer?.Presenter is not Visual viewport)
            return null;

        var clip = new Rect(viewport.Bounds.Size);
        var cards = new List<(Control Card, Point Position)>();
        foreach (var card in viewport.GetVisualDescendants().OfType<Control>())
        {
            if (!card.IsEffectivelyVisible || !(card.Classes.Contains("setting-card") || card.Classes.Contains("tool-tile"))
                || card.TranslatePoint(default, viewport) is not { } position)
                continue;
            var visible = clip.Intersect(new Rect(position, card.Bounds.Size));
            if (visible.Width > 0 && visible.Height > 0)
                cards.Add((card, position));
        }

        // Recycled containers have no stable visual-tree order. Anchor each row at its topmost card.
        cards.Sort((a, b) => a.Position.Y.CompareTo(b.Position.Y));
        for (var start = 0; start < cards.Count;)
        {
            var end = start + 1;
            while (end < cards.Count && cards[end].Position.Y <= cards[start].Position.Y + 2)
                end++;
            if (index < end)
                return cards.GetRange(start, end - start).OrderBy(c => c.Position.X).ElementAt(index - start).Card;
            start = end;
        }
        return null;
    }

    private static async Task<JsonObject> ScreenshotAsync(JsonObject args)
    {
        var themeArg = args["theme"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var hoverCardIndex = args["hover_card_index"]?.GetValue<int>();
        var widthArg = args["width"]?.GetValue<double>();

        var (bytes, pixelSize) = await await OnUiAsync(async () =>
        {
            var window = RequireMainWindow();
            var app = Application.Current;
            var savedTheme = app?.RequestedThemeVariant;
            var savedWidth = window.Width;
            var restoreLists = widthArg is >= 920 and <= 2400 || themeArg is "dark" or "light"
                ? window.CaptureProbeListState(RequireMainVm()) : null;
            Control? hoveredCard = null;
            var hadPreviewHover = false;
            var addedProbeInstant = !window.Classes.Contains("probe-instant");
            try
            {
                if (addedProbeInstant)
                    window.Classes.Add("probe-instant");
                if (app is not null && themeArg is "dark" or "light")
                    app.RequestedThemeVariant = themeArg == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
                if (widthArg is >= 920 and <= 2400)
                    window.Width = widthArg.Value;
                window.UpdateLayout();

                if (hoverCardIndex is >= 0 && VisibleCardAt(window, hoverCardIndex.Value) is { } card)
                {
                    hoveredCard = card;
                    hadPreviewHover = hoveredCard.Classes.Contains("preview-hover");
                    if (!hadPreviewHover)
                        hoveredCard.Classes.Add("preview-hover");
                    window.UpdateLayout();
                }

                var scaling = window.RenderScaling;
                var size = new PixelSize(
                    Math.Max(1, (int)Math.Ceiling(window.ClientSize.Width * scaling)),
                    Math.Max(1, (int)Math.Ceiling(window.ClientSize.Height * scaling)));

                using var bitmap = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
                bitmap.Render(window);
                using var stream = new MemoryStream();
                bitmap.Save(stream, PngBitmapEncoderOptions.Default);
                return (stream.ToArray(), size);
            }
            finally
            {
                if (!hadPreviewHover)
                    hoveredCard?.Classes.Remove("preview-hover");
                if (addedProbeInstant)
                    window.Classes.Remove("probe-instant");
                if (app is not null && themeArg is "dark" or "light" && savedTheme is not null)
                    app.RequestedThemeVariant = savedTheme;
                if (widthArg is >= 920 and <= 2400)
                    window.Width = savedWidth;
                window.UpdateLayout();
                if (restoreLists is not null)
                    await restoreLists();
            }
        });

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = $"Main window screenshot, {pixelSize.Width}x{pixelSize.Height}px.",
                },
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(bytes),
                    ["mimeType"] = "image/png",
                }),
        };
    }

    private static async Task<JsonObject> DiskSpaceMoveConfirmPreviewAsync(JsonObject args)
    {
        var scenario = args["scenario"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "batch_caution";
        var themeArg = args["theme"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var langArg = args["language"]?.GetValue<string>()?.Trim().ToLowerInvariant();

        var (bytes, _, summary) = await await OnUiAsync(() =>
            DiskSpaceMoveConfirmProbe.RenderPreviewAsync(scenario, themeArg, langArg));

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = summary,
                },
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(bytes),
                    ["mimeType"] = "image/png",
                }),
        };
    }

    private static async Task<JsonObject> DiskSpaceCleanConfirmPreviewAsync(JsonObject args)
    {
        var scenario = args["scenario"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "mixed_caution";
        var themeArg = args["theme"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var langArg = args["language"]?.GetValue<string>()?.Trim().ToLowerInvariant();

        var (bytes, _, summary) = await await OnUiAsync(() =>
            DiskSpaceCleanConfirmProbe.RenderPreviewAsync(RequireMainVm(), scenario, themeArg, langArg));

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = summary,
                },
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(bytes),
                    ["mimeType"] = "image/png",
                }),
        };
    }

    #endregion

    #region App probe tools

    private static async Task<JsonObject> DefenderStatusAsync(JsonObject args)
    {
        var status = await DefenderProtection.GetTamperProtectionStatus(forceRefresh: true);
        var hasThirdPartyAntivirus = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            AntiVirus.HasThirdPartyAntivirusInstalled
        );
        var itemsSummary = await OnUiAsync(() =>
        {
            if (Desktop?.MainWindow?.DataContext is not MainViewModel vm)
                return "unavailable";

            var defenderItems = vm.AntivirusGroups
                .SelectMany(group => group.Items)
                .Where(it => DefenderTamperProtectedRegistryItem.IsTamperProtectedNameKey(it.NameKey))
                .Select(it => $"{it.NameKey}(type={it.GetType().Name},optimized={it.IsOptimized},blocked={it.IsPrerequisiteBlocked})")
                .ToList();
            return defenderItems.Count == 0
                ? "missing"
                : string.Join("; ", defenderItems);
        });

        var runtimeValue = status.RuntimeIsEnabled?.ToString() ?? "unavailable";
        var realTimeValue = status.RealTimeProtectionEnabled?.ToString() ?? "unavailable";
        var runningModeValue = status.AmRunningMode ?? "unavailable";
        return ToolText(
            $"runtimeIsTamperProtected={runtimeValue}\n"
            + $"realTimeProtectionEnabled={realTimeValue}\n"
            + $"amRunningMode={runningModeValue}\n"
            + $"registryTamperProtection={status.RegistryValue}\n"
            + $"effectiveTamperProtectionOff={status.IsOff}\n"
            + $"isBlockingDefenderPolicies={status.IsBlockingDefenderPolicies}\n"
            + $"detectionSource={status.DetectionSource}\n"
            + $"hasThirdPartyAntivirus={hasThirdPartyAntivirus}\n"
            + $"tamperProtectedDefenderItems={itemsSummary}"
        );
    }

    private static async Task<JsonObject> OptimizationInitTimingsAsync(JsonObject args)
    {
        var top = Math.Clamp(args["top"]?.GetValue<int>() ?? 30, 1, 1000);

        var text = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();

            var items = vm.OptimizingGroups.Concat(vm.AntivirusGroups).Concat(vm.PersonalGroups)
                .SelectMany(group => group.Items)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine($"total_ms={vm.ItemsInitializationMilliseconds}");
            sb.AppendLine($"store_snapshot_ms={vm.StorePackageSnapshotMilliseconds} store_wait_ms={vm.StoreSnapshotWaitMilliseconds}");
            sb.AppendLine($"data_load_ms={vm.DataLoadMilliseconds} battery_ms={vm.BatteryCheckMilliseconds} detection_ms={vm.DetectionMilliseconds}");
            sb.AppendLine($"item_count={items.Count} items_sum_ms={items.Sum(item => item.InitializeMilliseconds)}");
            foreach (var item in items.OrderByDescending(item => item.InitializeMilliseconds).Take(top))
                sb.AppendLine($"  {item.InitializeMilliseconds,6} ms  {item.GetType().Name}  {item.NameKey}  optimized={item.IsOptimized}");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static async Task<JsonObject> ToolItemsAsync(JsonObject args)
    {
        var text = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();

            var sb = new StringBuilder();
            foreach (var group in vm.AllToolGroups)
            {
                sb.AppendLine($"[{group.NameKey}]");
                foreach (var item in group.Items)
                    sb.AppendLine($"  {item.NameKey} kind={item.ExecutionKind} available={item.IsAvailable} hasIcon={item.HasToolIcon} target={item.Target}");
            }
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static async Task<JsonObject> OptimizationItemsAsync(JsonObject args)
    {
        var categoryFilter = args["category"]?.GetValue<string>();
        var onlyNotOptimized = args["only_not_optimized"]?.GetValue<bool>() ?? false;

        var text = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();

            var categories = new (string Name, List<OptimizationGroup> Groups)[]
            {
                ("Optimizing", vm.OptimizingGroups),
                ("Antivirus", vm.AntivirusGroups),
                ("Personal", vm.PersonalGroups),
            };

            var sb = new StringBuilder();
            foreach (var (name, groups) in categories)
            {
                if (categoryFilter is { Length: > 0 }
                    && !string.Equals(name, categoryFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var group in groups)
                {
                    var items = onlyNotOptimized
                        ? group.Items.Where(item => !item.IsOptimized).ToList()
                        : [.. group.Items];
                    if (items.Count == 0)
                        continue;

                    sb.AppendLine($"[{name}] {group.NameKey} ({group.Name}, {items.Count})");
                    foreach (var item in items)
                        sb.AppendLine(
                            $"  optimized={item.IsOptimized} checked={item.IsChecked}"
                            + (item.IsPrerequisiteBlocked ? " blocked=True" : "")
                            + $" {item.NameKey}: {item.Name}");
                }
            }

            if (sb.Length == 0)
                sb.AppendLine("No matching optimization items.");
            return sb.ToString();
        });

        return ToolText(text);
    }

    private static string VerifyOptimizationGroups()
    {
        var vm = RequireMainVm();
        var langPath = Path.Join(AppPaths.ProgramDir, @"Data\Languages.tab");
        var translations = new Dictionary<string, (string En, string Zh)>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(langPath).Skip(1))
        {
            var cols = line.Split('\t');
            if (cols.Length >= 3 && cols[0].Length > 0)
                translations[cols[0]] = (cols[1], cols[2]);
        }

        var categories = new (string Name, List<OptimizationGroup> Groups)[]
        {
            ("Optimizing", vm.OptimizingGroups),
            ("Antivirus", vm.AntivirusGroups),
            ("Personal", vm.PersonalGroups),
        };

        var sb = new StringBuilder();
        var failures = new List<string>();
        var seenItemKeys = new HashSet<string>(StringComparer.Ordinal);
        var totalItems = 0;

        foreach (var (categoryName, groups) in categories)
        {
            var categoryTotal = groups.Sum(g => g.Items.Count);
            sb.AppendLine($"[{categoryName}] groups={groups.Count} items={categoryTotal}");

            var previousOrder = int.MinValue;
            foreach (var group in groups)
            {
                var order = MainViewModel.GetOptimizationGroupOrder(group.NameKey);
                if (order == int.MaxValue)
                    failures.Add($"{categoryName}/{group.NameKey}: missing explicit group order");
                if (order <= previousOrder)
                    failures.Add($"{categoryName}/{group.NameKey}: out of canonical order ({order} after {previousOrder})");
                previousOrder = order;

                if (string.Equals(group.NameKey, "System", StringComparison.Ordinal))
                    failures.Add($"{categoryName}: legacy catch-all group 'System' still present");

                if (!translations.TryGetValue(group.NameKey, out var lang)
                    || string.IsNullOrWhiteSpace(lang.En)
                    || string.IsNullOrWhiteSpace(lang.Zh)
                    || (string.Equals(lang.En, group.NameKey, StringComparison.Ordinal) && group.NameKey.Length > 10))
                {
                    failures.Add($"{categoryName}/{group.NameKey}: missing EN/ZH localization in Languages.tab");
                }

                var activeName = Localizer.Get(group.NameKey);
                if (string.IsNullOrWhiteSpace(activeName) || activeName != group.Name)
                    failures.Add($"{categoryName}/{group.NameKey}: active localized name mismatch ('{activeName}' vs '{group.Name}')");

                foreach (var item in group.Items)
                {
                    totalItems++;
                    if (!seenItemKeys.Add(item.NameKey))
                        failures.Add($"duplicate item NameKey: {item.NameKey}");
                }

                sb.AppendLine(
                    $"  {group.NameKey} ({lang.Zh} / {lang.En}): {group.Items.Count}"
                );
            }
        }

        sb.AppendLine();
        sb.AppendLine($"totalItems={totalItems} uniqueItemKeys={seenItemKeys.Count}");
        sb.AppendLine(
            failures.Count == 0
                ? "RESULT: PASS"
                : $"RESULT: FAIL ({failures.Count} failure(s): {string.Join("; ", failures)})"
        );
        return sb.ToString();
    }

    private static async Task<JsonObject> ServiceProbeAsync(JsonObject args)
    {
        var name = args["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
            return ToolText("name is required.", isError: true);

        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                var service = new WindowsService(name);
                var exists = service.Exists();
                var startMode = "n/a";
                if (exists)
                {
                    try
                    {
                        startMode = service.GetStartMode().ToString();
                    }
                    catch
                    {
                        startMode = "unknown";
                    }
                }
                return ToolText($"name={name}\nexists={exists}\nstartMode={startMode}");
            }
        );
    }

    private static async Task<JsonObject> ServiceItemProbeAsync(JsonObject args)
    {
        var nameKey = args["name_key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(nameKey))
            return ToolText("name_key is required.", isError: true);

        var includeLiveToggle = args["include_live_toggle"]?.GetValue<bool>() ?? false;

        var found = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            var categories = new (string Name, List<OptimizationGroup> Groups)[]
            {
                ("Optimizing", vm.OptimizingGroups),
                ("Antivirus", vm.AntivirusGroups),
                ("Personal", vm.PersonalGroups),
            };
            foreach (var (categoryName, groups) in categories)
            {
                foreach (var group in groups)
                {
                    foreach (var item in group.Items)
                    {
                        if (item is ServiceItem serviceItem
                            && string.Equals(item.NameKey, nameKey, StringComparison.Ordinal))
                        {
                            return (Category: categoryName, Item: serviceItem);
                        }
                    }
                }
            }
            return ((string Category, ServiceItem Item)?)null;
        });

        if (found is null)
            return ToolText($"ServiceItem '{nameKey}' not found.\nRESULT: FAIL", isError: true);

        var (category, item) = found.Value;
        var sb = new StringBuilder();
        var failures = new List<string>();

        sb.AppendLine($"category={category}");
        sb.AppendLine($"group={item.GroupNameKey}");
        sb.AppendLine($"nameKey={item.NameKey}");
        sb.AppendLine($"name={item.Name}");
        sb.AppendLine($"servicePattern={item.ServicePattern}");
        sb.AppendLine($"defaultStartMode={item.DefaultStartMode}");
        sb.AppendLine($"targetStartMode={item.TargetStartMode}");

        var (exists, initialStartMode) = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var svc = new WindowsService(item.ServicePattern);
                var ex = svc.Exists();
                WindowsService.StartMode? mode = ex ? svc.GetStartMode() : null;
                return (ex, mode);
            }
        );

        var initialOptimized = await OnUiAsync(() => item.IsOptimized);
        var initialChecked = await OnUiAsync(() => item.IsChecked);
        sb.AppendLine($"exists={exists}");
        sb.AppendLine($"initialStartMode={initialStartMode?.ToString() ?? "n/a"}");
        sb.AppendLine($"initialOptimized={initialOptimized}");
        sb.AppendLine($"initialChecked={initialChecked}");

        if (!exists || initialStartMode is null)
        {
            failures.Add($"service '{item.ServicePattern}' does not exist");
        }
        else if (includeLiveToggle)
        {
            var targetState = !initialOptimized;
            try
            {
                await OnUiAsync(() => item.SetIsOptimized(targetState)).Unwrap();
                var afterToggleOptimized = await OnUiAsync(() => item.IsOptimized);
                var afterToggleMode = await OptimizationExecutionScheduler.RunAsync(
                    OptimizationExecutionAffinity.Background,
                    () => new WindowsService(item.ServicePattern).GetStartMode()
                );
                sb.AppendLine($"afterToggleOptimized={afterToggleOptimized}");
                sb.AppendLine($"afterToggleStartMode={afterToggleMode}");

                if (afterToggleOptimized != targetState)
                    failures.Add($"afterToggleOptimized={afterToggleOptimized}, expected {targetState}");
                if (targetState && afterToggleMode < item.TargetStartMode)
                    failures.Add($"afterToggleStartMode={afterToggleMode}, expected >= {item.TargetStartMode}");
                if (!targetState && afterToggleMode != item.DefaultStartMode && afterToggleMode != initialStartMode.Value)
                    failures.Add($"afterToggleStartMode={afterToggleMode}, unexpected revert mode");

                await OnUiAsync(() => item.SetIsOptimized(initialOptimized)).Unwrap();
                var afterRevertOptimized = await OnUiAsync(() => item.IsOptimized);
                var afterRevertMode = await OptimizationExecutionScheduler.RunAsync(
                    OptimizationExecutionAffinity.Background,
                    () => new WindowsService(item.ServicePattern).GetStartMode()
                );
                sb.AppendLine($"afterRevertOptimized={afterRevertOptimized}");
                sb.AppendLine($"afterRevertStartMode={afterRevertMode}");

                if (afterRevertOptimized != initialOptimized)
                    failures.Add($"afterRevertOptimized={afterRevertOptimized}, expected {initialOptimized}");
                if (afterRevertMode != initialStartMode.Value)
                    failures.Add($"afterRevertStartMode={afterRevertMode}, expected {initialStartMode.Value}");
            }
            catch (Exception ex)
            {
                failures.Add($"live toggle threw: {ex.Message}");
            }
            finally
            {
                await OptimizationExecutionScheduler.RunAsync(
                    OptimizationExecutionAffinity.ExclusiveBackground,
                    () =>
                    {
                        var svc = new WindowsService(item.ServicePattern);
                        if (svc.Exists() && svc.GetStartMode() != initialStartMode.Value)
                        {
                            svc.SetStartMode(initialStartMode.Value);
                            if (initialStartMode.Value == WindowsService.StartMode.Automatic)
                                svc.Start();
                        }
                    }
                );
                await OnUiAsync(() => item.Initialize()).Unwrap();
            }
        }

        sb.AppendLine(
            failures.Count == 0
                ? "RESULT: PASS"
                : $"RESULT: FAIL ({failures.Count} failure(s): {string.Join("; ", failures)})"
        );
        var text = sb.ToString();
        return ToolText(text, isError: failures.Count > 0);
    }

    private static async Task<JsonObject> ServiceDeleteAsync(JsonObject args)
    {
        var name = args["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name))
            return ToolText("name is required.", isError: true);

        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            () =>
            {
                var service = new WindowsService(name);
                var existedBefore = service.Exists();
                var deleted = service.Delete();
                return ToolText(
                    $"name={name}\nexistedBefore={existedBefore}\ndeleted={deleted}\nexistsAfter={service.Exists()}"
                );
            }
        );
    }

    private static async Task<JsonObject> DriverRemoveProbeAsync(JsonObject args)
    {
        var services = (args["services"] as JsonArray)?
            .Select(n => n?.GetValue<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList() ?? [];
        var paths = (args["paths"] as JsonArray)?
            .Select(p => p?.GetValue<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList() ?? [];

        if (services.Count == 0 && paths.Count == 0)
            return ToolText("Provide at least one service name or path.", isError: true);

        var item = new DriverItem("DebugGroup", "DebugDriverName", "DebugDriverDescription");
        item.ServiceNames.AddRange(services);
        item.DriverPathPatterns.AddRange(paths);

        var failures = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            item.RemoveProduct
        );

        var succeeded =
            failures.RemainingServices.Count == 0 && failures.RemainingPaths.Count == 0;

        return ToolText(
            $"succeeded={succeeded}\n"
            + $"remainingServices=[{string.Join(", ", failures.RemainingServices)}]\n"
            + $"remainingPaths=[{string.Join(", ", failures.RemainingPaths)}]"
        );
    }

    private static async Task<JsonObject> TimeSyncStatusAsync(JsonObject args)
    {
        var status = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            WindowsTimeSynchronization.GetStatus
        );

        var itemText = await OnUiAsync(() =>
        {
            if (Desktop?.MainWindow?.DataContext is not MainViewModel vm)
                return "item=unavailable (MainViewModel is not available yet.)";

            for (var groupIndex = 0; groupIndex < vm.OptimizingGroups.Count; groupIndex++)
            {
                var group = vm.OptimizingGroups[groupIndex];
                for (var itemIndex = 0; itemIndex < group.Items.Count; itemIndex++)
                {
                    var item = group.Items[itemIndex];
                    if (item.NameKey != "EnableTimeSynchronizationName")
                        continue;

                    return $"itemNameKey={item.NameKey}\n"
                        + $"itemName={item.Name}\n"
                        + $"itemIsOptimized={item.IsOptimized}\n"
                        + $"itemIsChecked={item.IsChecked}\n"
                        + $"itemPath=MainVm.OptimizingGroups[{groupIndex}].Items[{itemIndex}]";
                }
            }

            return "item=not registered";
        });

        return ToolText(
            $"serviceExists={status.ServiceExists}\n"
            + $"serviceStartMode={status.ServiceStartMode}\n"
            + $"triggerCount={status.TriggerCount}\n"
            + $"type={status.Type}\n"
            + $"ntpClientEnabled={status.NtpClientEnabled}\n"
            + $"isEnabled={status.IsEnabled}\n"
            + itemText
        );
    }

    #endregion

    #region Disk space tools

    private static IClassicDesktopStyleApplicationLifetime RequireDesktop() =>
        Desktop ?? throw new InvalidOperationException("Desktop lifetime is not available yet.");

    private static Views.MainWindow RequireMainWindow() =>
        Desktop?.MainWindow as Views.MainWindow
            ?? throw new InvalidOperationException("MainWindow is not created yet.");

    private static MainViewModel RequireMainVm()
    {
        return Desktop?.MainWindow?.DataContext as MainViewModel
            ?? throw new InvalidOperationException("MainViewModel is not available yet.");
    }

    private static async Task<bool> WaitWithTimeoutAsync(Task work, TimeSpan timeout)
    {
        try
        {
            await work.WaitAsync(timeout);
            return false;
        }
        catch (TimeoutException)
        {
            _ = ObserveQueueRequestAsync(work);
            return true;
        }
    }

    private static string DescribeDiskSpaceItems(MainViewModel vm)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"systemDriveUsage={vm.SystemDriveUsageText}");
        sb.AppendLine($"summary={vm.DiskSpaceSummaryText}");
        sb.AppendLine($"busy={vm.IsDiskSpaceBusy}");
        sb.AppendLine($"diskScannedOnce={vm.DiskSpaceScannedOnce} startupScannedOnce={vm.StartupScannedOnce} startupScanning={vm.IsStartupScanning}");
        sb.AppendLine($"status={vm.StatusMessage}");
        sb.AppendLine($"queueRunning={vm.OperationQueue.IsRunning} queuePaused={vm.OperationQueue.IsPaused} hasCleanupWork={vm.OperationQueue.HasCleanupWork} isCleaning={vm.IsDiskSpaceCleaning} queueCurrent={vm.OperationQueue.CurrentItem?.NameKey} queuePending={vm.OperationQueue.PendingCount} canQueue={vm.CanQueueDiskSpace}");
        sb.AppendLine($"scanning={vm.IsDiskSpaceScanning} canScan={vm.CanScanDiskSpace} canClean={vm.CanCleanDiskSpace} progressVisible={vm.IsDiskSpaceProgressVisible} progressIndeterminate={vm.IsDiskSpaceProgressIndeterminate} progressPercent={vm.DiskSpaceProgressPercent:0.#}");
        if (vm.IsDiskSpaceProgressVisible)
            sb.AppendLine($"progressTitle=\"{vm.DiskSpaceProgressTitle}\" progressBadge=\"{vm.DiskSpaceProgressQueueBadge}\" progressStats=\"{vm.DiskSpaceProgressStatsText}\" progressDetail=\"{vm.DiskSpaceProgressDetail}\"");
        sb.AppendLine($"scanCommandEnabled={vm.ScanDiskSpaceCommand.CanExecute(null)} cleanCommandEnabled={vm.CleanCheckedDiskSpaceItemsCommand.CanExecute(null)} pauseCommandEnabled={vm.TogglePauseDiskSpaceCleanupCommand.CanExecute(null)} cancelCommandEnabled={vm.CancelDiskSpaceCleanupCommand.CanExecute(null)} moveCommandEnabled={vm.MoveCheckedDiskSpaceItemsCommand.CanExecute(null)}");

        for (var groupIndex = 0; groupIndex < vm.DiskSpaceGroups.Count; groupIndex++)
        {
            var group = vm.DiskSpaceGroups[groupIndex];
            sb.Append($"[{group.NameKey}] {group.Name} ({group.Items.Count})");
            sb.Append($" showGroupTargetDrive={group.ShowGroupTargetDrive} showGroupSelection={group.ShowGroupSelectionActions}");
            if (group.SelectedGroupTargetDrive is { } groupDrive)
                sb.Append($" groupTargetDrive={groupDrive.Root}");
            sb.AppendLine();
            for (var itemIndex = 0; itemIndex < group.Items.Count; itemIndex++)
            {
                var item = group.Items[itemIndex];
                sb.Append($"  {item.NameKey}: state={item.State} size={item.SizeText}");
                if (item.SizeBytes is { } bytes)
                    sb.Append($" bytes={bytes}");
                sb.Append($" large={item.IsLargeSize}");
                switch (item)
                {
                    case DiskSpaceCleanupItem cleanup:
                        sb.Append($" checked={cleanup.IsChecked} slow={cleanup.IsSlow} upperBound={cleanup.IsReclaimableUpperBound}");
                        sb.Append($" freedBytesKnown={cleanup.IsFreedBytesKnown}");
                        sb.Append($" queuePosition={cleanup.QueuePosition} paused={cleanup.IsPaused} canClean={vm.CleanDiskSpaceItemCommand.CanExecute(cleanup)}");
                        if (cleanup.HasDeterminateProgress)
                            sb.Append($" progressPercent={cleanup.ProgressPercent:0.#}");
                        if (cleanup.ProgressText.Length > 0)
                            sb.Append($" progress=\"{cleanup.ProgressText}\"");
                        if (cleanup.FreedBytes > 0)
                            sb.Append($" freed={cleanup.FreedBytes}");
                        break;
                    case DiskSpaceRelocationItem relocation:
                        sb.Append($" checked={relocation.IsChecked} canCheck={relocation.CanCheck} queuePosition={relocation.QueuePosition}");
                        sb.Append($" onSystemDrive={relocation.IsOnSystemDrive}");
                        sb.Append($" atDefault={relocation.IsAtDefaultLocation} canRestore={relocation.CanRestoreDefault}");
                        sb.Append($" location=\"{relocation.CurrentLocation}\"");
                        sb.Append($" default=\"{relocation.DefaultLocationText}\"");
                        sb.Append($" drives=[{string.Join(", ", relocation.TargetDrives.Select(d => d.Label))}]");
                        if (relocation.SelectedTargetDrive is { } drive)
                            sb.Append($" target=\"{relocation.GetTargetPath(drive)}\"");
                        sb.Append($" canMove={relocation.CanMove}");
                        if (relocation.HasDeterminateProgress)
                            sb.Append($" progressPercent={relocation.ProgressPercent:0.#}");
                        if (relocation.ProgressText.Length > 0)
                            sb.Append($" progress=\"{relocation.ProgressText}\"");
                        break;
                }
                if (!string.IsNullOrEmpty(item.ErrorMessage))
                    sb.Append($" error=\"{item.ErrorMessage}\"");
                if (item.HasStatusText)
                    sb.Append($" status=\"{item.StatusText}\"");
                sb.Append($" path=MainVm.DiskSpaceGroups[{groupIndex}].Items[{itemIndex}]");
                sb.AppendLine();
            }
        }

        var hidden = vm.AllRegisteredDiskSpaceItems
            .Where(item => !item.IsAvailable)
            .Select(item => item.NameKey)
            .ToList();
        if (hidden.Count > 0)
            sb.AppendLine($"hiddenCount={hidden.Count} hidden=[{string.Join(", ", hidden)}]");

        return sb.ToString();
    }

    private static async Task<JsonObject> DiskSpaceItemsAsync()
    {
        var text = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            vm.EnsureDiskSpaceItems();
            return DescribeDiskSpaceItems(vm);
        });
        return ToolText(text);
    }

    private static async Task<JsonObject> DiskSpaceScanAsync(JsonObject args)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 600, 1, 3600));

        // Start on the UI thread, wait off it: the UI invoker has its own short timeout.
        var scan = await OnUiAsync(() => RequireMainVm().ScanDiskSpaceAsync());
        var timedOut = await WaitWithTimeoutAsync(scan, timeout);

        var text = await OnUiAsync(() => DescribeDiskSpaceItems(RequireMainVm()));
        return ToolText((timedOut ? "TIMED OUT waiting for the scan; it keeps running.\n" : "") + text, timedOut);
    }

    private static async Task<JsonObject> DiskSpaceCleanAsync(JsonObject args)
    {
        var keys = args["items"] is JsonArray array
            ? array.Select(node => node?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        if (keys.Count == 0)
            return ToolText("'items' must list at least one cleanup item NameKey.", isError: true);

        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 1800, 1, 7200));

        var (clean, missing) = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            vm.EnsureDiskSpaceItems();
            var items = vm.DiskSpaceCleanupItems.Where(item => keys.Contains(item.NameKey)).ToList();
            var unknown = keys.Except(items.Select(i => i.NameKey), StringComparer.OrdinalIgnoreCase).ToList();
            return (vm.CleanDiskSpaceItemsAsync(items, confirm: false), unknown);
        });

        var timedOut = await WaitWithTimeoutAsync(clean, timeout);
        var freed = timedOut ? -1 : await clean;

        var text = await OnUiAsync(() => DescribeDiskSpaceItems(RequireMainVm()));
        var header = new StringBuilder();
        if (missing.Count > 0)
            header.AppendLine($"unknownItems={string.Join(", ", missing)}");
        header.AppendLine(timedOut ? "TIMED OUT waiting for the cleanup; it keeps running." : $"freedBytes={freed}");
        return ToolText(header + text, timedOut);
    }

    private static Task<JsonObject> DiskSpaceCleanupControlAsync(JsonObject args) => OnUiAsync(() =>
    {
        var vm = RequireMainVm();
        vm.EnsureDiskSpaceItems();
        var action = args["action"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var applied = action switch
        {
            "pause" => vm.OperationQueue.Pause(),
            "resume" => vm.OperationQueue.Resume(),
            "toggle_pause" => vm.TogglePauseDiskSpaceCleanupCommand.CanExecute(null) && Invoke(() => vm.TogglePauseDiskSpaceCleanupCommand.Execute(null)),
            "cancel" => vm.CancelDiskSpaceCleanupCommand.CanExecute(null) && Invoke(() => vm.CancelDiskSpaceCleanupCommand.Execute(null)),
            _ => throw new ArgumentException("action must be one of: pause, resume, toggle_pause, cancel."),
        };
        return ToolText($"action={action}\napplied={applied}\n" + DescribeDiskSpaceItems(vm));

        static bool Invoke(Action work) { work(); return true; }
    });

    private static Task<JsonObject> DiskSpaceEnqueueAsync(JsonObject args) => OnUiAsync(() =>
    {
        var vm = RequireMainVm();
        vm.EnsureDiskSpaceItems();
        var item = vm.DiskSpaceItems.FirstOrDefault(item => string.Equals(item.NameKey,
            args["item"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
        var action = args["action"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        Task request;
        if (item is DiskSpaceCleanupItem cleanup && action == "clean"
            && vm.CleanDiskSpaceItemCommand.CanExecute(cleanup))
            request = vm.CleanDiskSpaceItemsAsync([cleanup], confirm: false);
        else if (item is DiskSpaceRelocationItem relocation && action == "move"
            && vm.MoveDiskSpaceItemCommand.CanExecute(relocation))
        {
            var driveArg = args["drive"]?.GetValue<string>();
            var root = string.IsNullOrWhiteSpace(driveArg) ? null : driveArg.Trim().TrimEnd('\\', '/', ':');
            var drive = root is null ? relocation.SelectedTargetDrive : relocation.TargetDrives.FirstOrDefault(
                drive => string.Equals(drive.Root.TrimEnd('\\', ':'), root, StringComparison.OrdinalIgnoreCase));
            if (drive is null)
                return ToolText("Unknown or unavailable destination drive.", isError: true);
            request = vm.MoveDiskSpaceItemAsync(relocation, drive, confirm: false);
        }
        else if (item is DiskSpaceRelocationItem restore && action == "restore"
            && vm.RestoreDiskSpaceItemDefaultCommand.CanExecute(restore))
            request = vm.RestoreDiskSpaceItemDefaultAsync(restore, confirm: false);
        else
            return ToolText("Not queued: item/action is unknown, not ready, empty, running or already queued.", isError: true);
        _ = ObserveQueueRequestAsync(request);
        return ToolText("accepted=true\n" + DescribeDiskSpaceItems(vm));
    });

    private static async Task ObserveQueueRequestAsync(Task request)
    {
        try { await request; }
        catch (Exception ex) { Log.ZLogError(ex, $"Queued debug disk operation failed"); }
    }

    private static async Task<(DiskSpaceRelocationItem Item, DriveOption? Drive)> ResolveRelocationTargetAsync(
        string key, string? driveArg)
    {
        return await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            vm.EnsureDiskSpaceItems();
            var found = vm.DiskSpaceRelocationItems.FirstOrDefault(i =>
                string.Equals(i.NameKey, key, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Unknown relocation item '{key}'.");

            DriveOption? target;
            if (string.IsNullOrWhiteSpace(driveArg))
            {
                target = found.SelectedTargetDrive;
            }
            else
            {
                var letter = driveArg.Trim().TrimEnd('\\', '/', ':').ToUpperInvariant();
                target = found.TargetDrives.FirstOrDefault(d =>
                        d.Letter.TrimEnd(':').Equals(letter, StringComparison.OrdinalIgnoreCase))
                    ?? DiskSpaceItemManager.GetTargetDrives().FirstOrDefault(d =>
                        d.Letter.TrimEnd(':').Equals(letter, StringComparison.OrdinalIgnoreCase));
            }

            return (found, target);
        });
    }

    private static async Task<JsonObject> DiskSpaceRelocationCheckAsync(JsonObject args)
    {
        var key = McpHost.RequiredString(args, "item");
        var (item, drive) = await ResolveRelocationTargetAsync(key, args["drive"]?.GetValue<string>());

        if (drive is null)
            return ToolText("No target drive: pass 'drive' or scan first so the item has a selected drive.", isError: true);

        var targetPath = await OnUiAsync(() => item.GetTargetPath(drive));
        var (ok, error) = await OnUiAsync(() => item.CheckAsync(drive)).Unwrap();

        var text = await OnUiAsync(() =>
            $"item={item.NameKey}\n"
            + $"currentLocation={item.CurrentLocation}\n"
            + $"onSystemDrive={item.IsOnSystemDrive}\n"
            + $"drive={drive.Letter}\n"
            + $"targetPath={targetPath}\n"
            + $"requiresReboot={item.RequiresReboot}\n"
            + $"validationPassed={ok}\n"
            + $"validationError={error ?? ""}");
        return ToolText(text);
    }

    private static async Task<JsonObject> DiskSpaceRelocateAsync(JsonObject args)
    {
        var key = McpHost.RequiredString(args, "item");
        var targetPath = args["target_path"]?.GetValue<string>();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 1800, 1, 7200));

        var (item, drive) = await ResolveRelocationTargetAsync(key, args["drive"]?.GetValue<string>());

        Task<(bool Succeeded, string? Error)> work;
        string describedTarget;
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            if (item is not UserFolderRelocationItem folder)
                return ToolText("'target_path' is only supported for user folder items.", isError: true);
            describedTarget = targetPath;
            work = OnUiAsync(() => folder.RedirectToAsync(targetPath)).Unwrap();
        }
        else
        {
            if (drive is null)
                return ToolText("No target drive: pass 'drive' or 'target_path', or scan first.", isError: true);
            describedTarget = await OnUiAsync(() => item.GetTargetPath(drive));
            work = OnUiAsync(async () =>
            {
                var ok = await RequireMainVm().MoveDiskSpaceItemAsync(item, drive, confirm: false);
                return (ok, ok ? null : item.ErrorMessage);
            }).Unwrap();
        }

        var timedOut = await WaitWithTimeoutAsync(work, timeout);
        var (succeeded, error) = timedOut ? (false, "TIMED OUT; the operation keeps running.") : await work;

        // Re-read so the report shows where the folder is now.
        if (!timedOut)
            await OnUiAsync(() => item.RefreshAsync()).Unwrap();

        var state = await OnUiAsync(() =>
            $"item={item.NameKey}\n"
            + $"target={describedTarget}\n"
            + $"succeeded={succeeded}\n"
            + $"error={error ?? ""}\n"
            + $"currentLocation={item.CurrentLocation}\n"
            + $"onSystemDrive={item.IsOnSystemDrive}\n"
            + $"state={item.State}\n"
            + $"status={item.StatusText}");
        return ToolText(state, !succeeded);
    }

    private static async Task<JsonObject> DiskSpaceRestoreDefaultAsync(JsonObject args)
    {
        var key = McpHost.RequiredString(args, "item");
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 1800, 1, 7200));

        var (item, _) = await ResolveRelocationTargetAsync(key, null);
        var work = OnUiAsync(() => RequireMainVm().RestoreDiskSpaceItemDefaultAsync(item, confirm: false)).Unwrap();
        var timedOut = await WaitWithTimeoutAsync(work, timeout);
        var succeeded = !timedOut && await work;

        var state = await OnUiAsync(() =>
            $"item={item.NameKey}\n"
            + $"default={item.DefaultLocationText}\n"
            + $"succeeded={succeeded}\n"
            + $"error={(timedOut ? "TIMED OUT; the operation keeps running." : item.ErrorMessage ?? "")}\n"
            + $"currentLocation={item.CurrentLocation}\n"
            + $"atDefault={item.IsAtDefaultLocation}\n"
            + $"state={item.State}\n"
            + $"status={item.StatusText}");
        return ToolText(state, !succeeded);
    }

    private static async Task<JsonObject> DiskSpaceMoveCheckedAsync(JsonObject args)
    {
        var keys = args["items"] is JsonArray array
            ? array.Select(node => node?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 1800, 1, 7200));

        var work = OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            vm.EnsureDiskSpaceItems();
            if (keys is not null)
                foreach (var item in vm.DiskSpaceRelocationItems)
                    item.IsChecked = keys.Contains(item.NameKey) && item.CanCheck;
            return vm.MoveCheckedDiskSpaceItemsAsync(confirm: false);
        }).Unwrap();

        var timedOut = await WaitWithTimeoutAsync(work, timeout);
        var (succeeded, failed) = timedOut ? (0, 0) : await work;

        var text = await OnUiAsync(() => DescribeDiskSpaceItems(RequireMainVm()));
        var header = timedOut
            ? "TIMED OUT waiting for the batch move; it keeps running.\n"
            : $"succeeded={succeeded} failed={failed}\nstatus={await OnUiAsync(() => RequireMainVm().StatusMessage)}\n";
        return ToolText(header + text, timedOut);
    }

    private static async Task<JsonObject> DiskSpaceTreeScanAsync(JsonObject args)
    {
        var root = args["root"]?.GetValue<string>();
        var forceWin32 = args["force_win32"]?.GetValue<bool>() ?? false;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 120, 1, 1800));

        var tree = await OnUiAsync(() => RequireMainVm().DiskTreeIndex);
        using var cts = new CancellationTokenSource(timeout);
        var result = await tree.ScanAsync(root, forceWin32, progress: null, cts.Token);
        var topChildren = tree.GetChildren(result.RootPath, includeDirectFiles: true, limit: 20, cts.Token);
        var relocated = tree.GetRelocatedDirectories();

        var sb = new StringBuilder();
        sb.AppendLine($"root={result.RootPath}");
        sb.AppendLine($"engine={result.Engine}");
        sb.AppendLine($"elapsedMs={result.ElapsedMilliseconds}");
        sb.AppendLine($"indexedBytes={result.IndexedBytes} ({ByteSize.Format(result.IndexedBytes)})");
        sb.AppendLine($"volumeTotalBytes={result.VolumeTotalBytes} ({ByteSize.Format(result.VolumeTotalBytes)}) volumeFreeBytes={result.VolumeFreeBytes} ({ByteSize.Format(result.VolumeFreeBytes)})");
        sb.AppendLine($"totalFiles={result.TotalFiles} totalDirectories={result.TotalDirectories} relocatedCount={relocated.Count}");
        sb.AppendLine($"topEntries ({topChildren.Count}):");
        foreach (var child in topChildren)
        {
            var share = result.IndexedBytes > 0 ? child.SizeBytes * 100.0 / result.IndexedBytes : 0;
            var kind = child.IsJunction ? "junction"
                : child.IsSymbolicLink ? "symlink"
                : child.IsDirectory ? "dir"
                : "file";
            var extra = child.ReparseTarget is not null ? $" -> {child.ReparseTarget}" : "";
            sb.AppendLine($"  [{kind}] {child.Name} size={child.SizeBytes} ({ByteSize.Format(child.SizeBytes)}, {share:0.0}%) files={child.SubtreeFileCount} dirs={child.SubtreeDirCount}{extra}");
        }
        return ToolText(sb.ToString());
    }

    private static async Task<JsonObject> DiskSpaceTreeListAsync(JsonObject args)
    {
        var pathArg = args["path"]?.GetValue<string>();
        var includeFiles = args["include_files"]?.GetValue<bool>() ?? true;
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 100, 1, 1000);

        var tree = await OnUiAsync(() =>
        {
            if (!string.IsNullOrWhiteSpace(pathArg))
            {
                var pathRoot = RelocationPathMapper.NormalizeDriveRoot(Path.GetPathRoot(pathArg));
                if (!string.IsNullOrEmpty(pathRoot)
                    && RequireMainWindow().TryGetDiskSpaceAnalysisWindow(pathRoot) is { } driveWin)
                {
                    return driveWin.ViewModel.DiskTreeIndex;
                }
            }
            return RequireMainVm().DiskTreeIndex;
        });
        if (!tree.HasIndex)
        {
            var defaultRoot = !string.IsNullOrWhiteSpace(pathArg)
                ? RelocationPathMapper.NormalizeDriveRoot(Path.GetPathRoot(pathArg)) ?? DiskSpaceItemManager.SystemDriveRoot
                : DiskSpaceItemManager.SystemDriveRoot;
            await tree.ScanAsync(defaultRoot);
        }

        var targetPath = string.IsNullOrWhiteSpace(pathArg) ? tree.RootPath : DirectoryJunction.NormalizeDisplayPath(pathArg);
        var node = tree.FindNode(targetPath);
        if (node is null)
            return ToolText($"Path not found in current tree index (root={tree.RootPath}): {targetPath}", isError: true);

        var children = tree.GetChildren(targetPath, includeFiles, limit);
        var guardCtx = DiskPathGuardContext.CreateLive();
        var mapperCtx = RelocationPathMapperContext.CreateLive();
        var rootTotal = tree.Root?.SizeBytes ?? 0;

        var sb = new StringBuilder();
        sb.AppendLine($"path={node.FullPath} engine={tree.Engine} size={node.SizeBytes} ({ByteSize.Format(node.SizeBytes)}) directFiles={node.DirectFileCount} subtreeFiles={node.SubtreeFileCount} subtreeDirs={node.SubtreeDirCount} isReparse={node.IsReparsePoint} reparseTag=0x{node.ReparseTag:X8} accessDenied={node.IsAccessDenied}");
        sb.AppendLine($"entries={children.Count}");

        foreach (var child in children)
        {
            var kind = child.IsJunction ? "junction"
                : child.IsSymbolicLink ? "symlink"
                : child.IsCloudPlaceholder && child.IsDirectory ? "cloud_dir"
                : child.IsCloudPlaceholder ? "cloud_file"
                : child.IsDirectory ? "dir"
                : "file";
            var guard = DiskPathGuard.Evaluate(child.FullPath, DiskPathAction.Relocate, includeRuntimeChecks: false, guardCtx);
            var route = child.IsDirectory
                ? RelocationPathMapper.Resolve(child.FullPath, null, mapperCtx)
                : null;
            var parentPct = child.ShareOfParent * 100.0;
            var volPct = rootTotal > 0 ? child.SizeBytes * 100.0 / rootTotal : 0;

            sb.Append($"  [{kind}] {child.Name} | size={child.SizeBytes} ({ByteSize.Format(child.SizeBytes)}) | parent={parentPct:0.0}% vol={volPct:0.0}%");
            if (child.IsDirectory)
                sb.Append($" | files={child.SubtreeFileCount} dirs={child.SubtreeDirCount}");
            if (child.IsReparsePoint)
                sb.Append($" | tag=0x{child.ReparseTag:X8} target={child.ReparseTarget ?? "(unknown)"} relocated={child.IsRelocatedJunction}");
            if (child.IsAccessDenied)
                sb.Append(" | accessDenied=true");
            sb.Append($" | guard={guard.Tier}({guard.ReasonCode})");
            if (route is not null)
                sb.Append($" | route={route.Route}" + (route.DedicatedItemNameKey is not null ? $"({route.DedicatedItemNameKey})" : ""));
            sb.AppendLine();
        }

        if (string.Equals(node.FullPath, tree.RootPath, StringComparison.OrdinalIgnoreCase))
        {
            var relocated = tree.GetRelocatedDirectories();
            sb.AppendLine($"relocatedInventory={relocated.Count}");
            foreach (var rec in relocated)
                sb.AppendLine($"  relocated: {rec.SourcePath} -> {rec.TargetPath} managed={rec.IsManaged} linkExists={rec.LinkExists} targetExists={rec.TargetExists} lastKnownBytes={rec.LastKnownBytes}");
        }

        return ToolText(sb.ToString());
    }

    private static async Task<JsonObject> DiskSpaceTreePlanAsync(JsonObject args)
    {
        var path = McpHost.RequiredString(args, "path");
        var actionStr = (args["action"]?.GetValue<string>() ?? "relocate").Trim().ToLowerInvariant();
        var targetDrive = args["target_drive"]?.GetValue<string>();
        var deleteModeStr = (args["junction_delete_mode"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
        var checkLocks = args["check_locks"]?.GetValue<bool>() ?? true;

        var action = actionStr switch
        {
            "relocate" => DiskPathAction.Relocate,
            "restore" => DiskPathAction.Restore,
            "delete" => DiskPathAction.Delete,
            _ => throw new ArgumentException("action must be relocate | restore | delete."),
        };
        var deleteMode = ParseJunctionDeleteMode(deleteModeStr);
        var tree = await OnUiAsync(() => RequireMainVm().DiskTreeIndex);

        var plan = await Task.Run(() =>
            DirectoryJunctionRelocator.Plan(
                path,
                action,
                targetDrive,
                deleteMode,
                checkLocks,
                tree.HasIndex ? tree : null
            )
        );

        var sb = new StringBuilder();
        sb.AppendLine($"sourcePath={plan.SourcePath}");
        sb.AppendLine($"action={plan.Action}");
        sb.AppendLine($"canProceed={plan.CanProceed}");
        sb.AppendLine($"guardTier={plan.Guard.Tier} reasonCode={plan.Guard.ReasonCode}");
        if (plan.Guard.Reasons.Count > 0)
            sb.AppendLine($"guardReasons={string.Join(" | ", plan.Guard.Reasons)}");
        sb.AppendLine($"route={plan.Route.Route} dedicatedItem={plan.Route.DedicatedItemNameKey ?? ""} dedicatedKind={plan.Route.DedicatedKind ?? ""} allowJunctionFallback={plan.Route.AllowJunctionFallback}");
        sb.AppendLine($"mappedTargetPath={plan.ResolvedTargetPath ?? plan.Route.MappedTargetPath ?? ""}");
        sb.AppendLine($"isSourceJunction={plan.IsSourceJunction} currentJunctionTarget={plan.CurrentJunctionTarget ?? ""}");
        sb.AppendLine($"requiredBytes={plan.RequiredBytes} ({ByteSize.Format(plan.RequiredBytes)}) availableBytes={plan.AvailableBytes} ({ByteSize.Format(plan.AvailableBytes)})");
        sb.AppendLine($"lockingProcesses={plan.Guard.LockingProcesses.Count}");
        foreach (var proc in plan.Guard.LockingProcesses)
            sb.AppendLine($"  lock: pid={proc.ProcessId} name={proc.ProcessName} app=\"{proc.ApplicationName}\" source={proc.Source} exe={proc.ExecutablePath ?? ""}");
        sb.AppendLine($"matchingServices={plan.Guard.MatchingServices.Count}");
        foreach (var svc in plan.Guard.MatchingServices)
            sb.AppendLine($"  service: name={svc.ServiceName} display=\"{svc.DisplayName}\" running={svc.IsRunning} image={svc.ImagePath}");
        if (plan.ValidationErrors.Count > 0)
            sb.AppendLine($"validationErrors={string.Join(" | ", plan.ValidationErrors)}");

        return ToolText(sb.ToString());
    }

    private static async Task<JsonObject> DiskSpaceTreeActionAsync(JsonObject args)
    {
        var path = McpHost.RequiredString(args, "path");
        var actionStr = McpHost.RequiredString(args, "action").Trim().ToLowerInvariant();
        var confirm = args["confirm"]?.GetValue<bool>() ?? false;
        if (!confirm)
            return ToolText("Refused: confirm=true is required to execute disk_space_tree_action.", isError: true);

        var action = actionStr switch
        {
            "relocate" => DiskPathAction.Relocate,
            "restore" => DiskPathAction.Restore,
            "delete" => DiskPathAction.Delete,
            _ => throw new ArgumentException("action must be relocate | restore | delete."),
        };
        var targetDrive = args["target_drive"]?.GetValue<string>();
        var deleteMode = ParseJunctionDeleteMode((args["junction_delete_mode"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant());
        var confirmHighRisk = args["confirm_high_risk"]?.GetValue<bool>() ?? false;
        var allowJunctionForDedicated = args["allow_junction_for_dedicated"]?.GetValue<bool>() ?? false;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 1800, 1, 7200));

        var work = OnUiAsync(() =>
        {
            var pathRoot = RelocationPathMapper.NormalizeDriveRoot(Path.GetPathRoot(path));
            var targetIndex = !string.IsNullOrEmpty(pathRoot)
                && RequireMainWindow().TryGetDiskSpaceAnalysisWindow(pathRoot) is { } driveWin
                    ? driveWin.ViewModel.DiskTreeIndex
                    : null;
            return RequireMainVm().ExecuteDiskTreeActionAsync(
                path,
                action,
                targetDrive,
                deleteMode,
                confirmHighRisk,
                allowJunctionForDedicated,
                targetIndex
            );
        }).Unwrap();

        var timedOut = await WaitWithTimeoutAsync(work, timeout);
        if (timedOut)
            return ToolText("TIMED OUT waiting for queued tree action; it keeps running.", isError: true);

        var outcome = await work;
        var text = $"succeeded={outcome.Succeeded}\n"
            + $"cancelled={outcome.Cancelled}\n"
            + $"action={outcome.Action}\n"
            + $"sourcePath={outcome.SourcePath}\n"
            + $"targetPath={outcome.TargetPath ?? ""}\n"
            + $"freedBytes={outcome.FreedBytes} ({ByteSize.Format(outcome.FreedBytes)})\n"
            + $"transferredBytes={outcome.TransferredBytes} ({ByteSize.Format(outcome.TransferredBytes)})\n"
            + $"leftoverCount={outcome.LeftoverCount}\n"
            + $"error={outcome.Error ?? ""}";
        return ToolText(text, isError: !outcome.Succeeded);
    }

    private static JunctionDeleteMode ParseJunctionDeleteMode(string value) => value switch
    {
        "" => JunctionDeleteMode.Unspecified,
        "link_only" or "linkonly" => JunctionDeleteMode.LinkOnly,
        "link_and_target" or "linkandtarget" => JunctionDeleteMode.LinkAndTarget,
        _ => throw new ArgumentException("junction_delete_mode must be link_only | link_and_target."),
    };

    private static Task<JsonObject> DiskSpaceSelectSubViewAsync(JsonObject args) => OnUiAsync(() =>
    {
        var mode = McpHost.RequiredString(args, "mode").Trim().ToLowerInvariant();
        var subView = mode switch
        {
            "cleanup" => Views.DiskSpaceSubViewMode.Cleanup,
            "tree" => Views.DiskSpaceSubViewMode.Tree,
            _ => throw new ArgumentException("mode must be cleanup | tree."),
        };
        var vm = RequireMainVm();
        vm.SelectedTabIndex = MainViewModel.DiskSpaceTabIndex;
        vm.DiskSpaceSubView = subView;
        return ToolText(
            $"subView={vm.DiskSpaceSubView}\n"
            + $"hasTreeIndex={vm.DiskTreeIndex.HasIndex}\n"
            + $"treeScanning={vm.IsDiskTreeScanning}\n"
            + $"treeRows={vm.DiskTreeRows.Count}\n"
            + $"relocatedCount={vm.DiskTreeRelocatedCount}");
    });

    private static async Task<JsonObject> DiskSpaceTreeSwitchTimingsAsync(JsonObject args)
    {
        var switchNow = args["switch_now"]?.GetValue<bool>() ?? false;
        var waitForTreeReady = args["wait_for_tree_ready"]?.GetValue<bool>() ?? switchNow;
        var monitorMs = args["monitor_ms"]?.GetValue<int>() ?? 0;
        var timeoutSeconds = args["timeout_seconds"]?.GetValue<int>() ?? 15;
        var clearTrace = args["clear_trace"]?.GetValue<bool>() ?? false;

        var result = await DiskSpaceTreeSwitchProbe.RunAsync(
            RequireMainVm,
            switchNow,
            waitForTreeReady,
            monitorMs,
            timeoutSeconds,
            clearTrace
        );
        return ToolText(result.ToJsonString());
    }

    private static Task<JsonObject> DiskSpaceTreeDrivesAsync() => OnUiAsync(() =>
    {
        var vm = RequireMainVm();
        var mainWin = RequireMainWindow();
        vm.RefreshAnalyzableDrivesCore();

        var drivesJson = new JsonArray();
        foreach (var d in vm.AnalyzableDrives)
        {
            drivesJson.Add(new JsonObject
            {
                ["root"] = d.Root,
                ["letter"] = d.Letter,
                ["bareLetter"] = d.BareLetter,
                ["volumeLabel"] = d.VolumeLabel,
                ["driveType"] = d.DriveType.ToString(),
                ["driveFormat"] = d.DriveFormat,
                ["totalBytes"] = d.TotalBytes,
                ["freeBytes"] = d.FreeBytes,
                ["usedBytes"] = d.UsedBytes,
                ["usedPercent"] = Math.Round(d.UsedPercent, 2),
                ["isSystemDrive"] = d.IsSystemDrive,
                ["supportsRelocation"] = d.SupportsRelocation,
                ["isSsd"] = d.IsSsd,
                ["isWindowOpen"] = d.IsWindowOpen,
            });
        }

        var result = new JsonObject
        {
            ["systemDriveRoot"] = DiskSpaceItemManager.SystemDriveRoot,
            ["openWindowCount"] = mainWin.GetOpenDiskSpaceAnalysisWindows().Count,
            ["drives"] = drivesJson,
        };
        return ToolText(result.ToJsonString());
    });

    private static async Task<JsonObject> DiskSpaceTreeOpenDriveAsync(JsonObject args)
    {
        var driveArg = McpHost.RequiredString(args, "drive");
        var autoScan = args["auto_scan"]?.GetValue<bool>() ?? true;
        var waitForScan = args["wait_for_scan"]?.GetValue<bool>() ?? false;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 120, 1, 1800));

        var openInfo = await OnUiAsync(() =>
        {
            var mainWin = RequireMainWindow();
            var vm = RequireMainVm();
            var (openedNew, reused, win, error) = mainWin.OpenDiskSpaceAnalysisForDrive(driveArg, autoScan: autoScan, activate: true);
            return (openedNew, reused, win, error, vm, mainWin);
        });

        if (!string.IsNullOrWhiteSpace(openInfo.error))
            return ToolText(openInfo.error, isError: true);

        var timedOut = false;
        if (waitForScan)
        {
            if (openInfo.win is { } driveWin)
            {
                timedOut = !await driveWin.ViewModel.WaitForScanAsync(timeout);
            }
            else
            {
                var deadline = DateTime.UtcNow + timeout;
                while (await OnUiAsync(() => openInfo.vm.IsDiskTreeScanning))
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        timedOut = true;
                        break;
                    }
                    await Task.Delay(100);
                }
            }
        }

        var payload = await OnUiAsync(() =>
        {
            var mainWin = openInfo.mainWin;
            var vm = openInfo.vm;
            if (openInfo.win is { } driveWin)
            {
                return new JsonObject
                {
                    ["target"] = "drive_window",
                    ["openedInNewWindow"] = openInfo.openedNew,
                    ["reusedExistingWindow"] = openInfo.reused,
                    ["timedOut"] = timedOut,
                    ["openWindowCount"] = mainWin.GetOpenDiskSpaceAnalysisWindows().Count,
                    ["window"] = BuildDriveWindowSnapshot(driveWin, includeRows: false, rowLimit: 0),
                };
            }

            return new JsonObject
            {
                ["target"] = "main_window",
                ["openedInNewWindow"] = false,
                ["reusedExistingWindow"] = false,
                ["timedOut"] = timedOut,
                ["openWindowCount"] = mainWin.GetOpenDiskSpaceAnalysisWindows().Count,
                ["mainWindow"] = BuildMainWindowDiskTreeSnapshot(vm),
            };
        });

        return ToolText(payload.ToJsonString(), isError: timedOut);
    }

    private static Task<JsonObject> DiskSpaceTreeWindowsAsync(JsonObject args) => OnUiAsync(() =>
    {
        var driveFilter = args["drive"]?.GetValue<string>();
        var normalizedFilter = string.IsNullOrWhiteSpace(driveFilter)
            ? null
            : RelocationPathMapper.NormalizeDriveRoot(driveFilter);
        var includeRows = args["include_rows"]?.GetValue<bool>() ?? false;
        var rowLimit = Math.Clamp(args["row_limit"]?.GetValue<int>() ?? 30, 1, 200);

        var mainWin = RequireMainWindow();
        var vm = RequireMainVm();
        var windows = mainWin.GetOpenDiskSpaceAnalysisWindows();
        if (!string.IsNullOrEmpty(normalizedFilter))
        {
            windows = windows
                .Where(w => string.Equals(w.ViewModel.DriveRoot, normalizedFilter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var windowsJson = new JsonArray();
        foreach (var win in windows)
            windowsJson.Add(BuildDriveWindowSnapshot(win, includeRows, rowLimit));

        var result = new JsonObject
        {
            ["openWindowCount"] = mainWin.GetOpenDiskSpaceAnalysisWindows().Count,
            ["matchedWindowCount"] = windows.Count,
            ["mainWindow"] = BuildMainWindowDiskTreeSnapshot(vm),
            ["windows"] = windowsJson,
        };
        return ToolText(result.ToJsonString());
    });

    private static async Task<JsonObject> DiskSpaceTreeWindowInteractAsync(JsonObject args)
    {
        var driveArg = McpHost.RequiredString(args, "drive");
        var action = McpHost.RequiredString(args, "action").Trim().ToLowerInvariant();
        var pathArg = args["path"]?.GetValue<string>();
        var rowKeyArg = args["row_key"]?.GetValue<string>();
        var queryArg = args["query"]?.GetValue<string>() ?? "";
        var enabledArg = args["enabled"]?.GetValue<bool>() ?? false;
        var expandArg = args["expand"]?.GetValue<bool>() ?? true;
        var keyArg = args["key"]?.GetValue<string>() ?? "";
        var timeout = TimeSpan.FromSeconds(Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 120, 1, 1800));

        var win = await OnUiAsync(() => RequireMainWindow().TryGetDiskSpaceAnalysisWindow(driveArg));
        if (win is null)
            return ToolText($"No open Space Analysis window for drive '{driveArg}'.", isError: true);

        var vm = win.ViewModel;
        var extra = new JsonObject();
        var actionOk = true;
        string? error = null;

        switch (action)
        {
            case "scan":
                await OnUiAsync(() =>
                {
                    _ = vm.ScanDiskTreeAsync();
                    return true;
                });
                break;

            case "cancel":
                await OnUiAsync(() =>
                {
                    extra["wasScanning"] = vm.IsDiskTreeScanning;
                    vm.CancelScan();
                    return true;
                });
                break;

            case "wait_scan":
            {
                var finished = await vm.WaitForScanAsync(timeout);
                extra["finished"] = finished;
                actionOk = finished;
                if (!finished)
                    error = "Timed out waiting for drive scan.";
                break;
            }

            case "navigate":
                if (string.IsNullOrWhiteSpace(pathArg))
                    return ToolText("'path' is required for action=navigate.", isError: true);
                actionOk = await OnUiAsync(() => vm.NavigateToDiskTreePathCore(pathArg, expandTarget: expandArg));
                if (!actionOk)
                    error = $"Path not found in drive {vm.DriveRoot} tree: {pathArg}";
                break;

            case "toggle":
            {
                var targetKey = !string.IsNullOrWhiteSpace(rowKeyArg) ? rowKeyArg : pathArg;
                if (string.IsNullOrWhiteSpace(targetKey))
                    return ToolText("'row_key' or 'path' is required for action=toggle.", isError: true);
                var toggleTask = await OnUiAsync(() =>
                {
                    var row = vm.DiskTreeRows.FirstOrDefault(r =>
                        string.Equals(r.RowKey, targetKey, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.FullPath, targetKey, StringComparison.OrdinalIgnoreCase));
                    if (row is null)
                        return (Task?)null;
                    return vm.ToggleDiskTreeRowAsync(row);
                });
                if (toggleTask is null)
                {
                    actionOk = false;
                    error = $"Visible row not found for '{targetKey}'.";
                }
                else
                {
                    await toggleTask;
                }
                break;
            }

            case "collapse_all":
                await OnUiAsync(() =>
                {
                    vm.CollapseAllDiskTreeCommand.Execute(null);
                    return true;
                });
                break;

            case "search":
                await OnUiAsync(() => vm.SearchText = queryArg);
                break;

            case "hide_small":
                await OnUiAsync(() => vm.HideSmallDiskTreeItems = enabledArg);
                break;

            case "key":
                if (string.IsNullOrWhiteSpace(keyArg))
                    return ToolText("'key' is required for action=key.", isError: true);
                actionOk = await await OnUiAsync(() => vm.HandleDiskTreeKeyNavigationAsync(keyArg));
                break;

            case "rescan_folder":
            {
                if (string.IsNullOrWhiteSpace(pathArg))
                    return ToolText("'path' is required for action=rescan_folder.", isError: true);
                var rescanTask = await OnUiAsync(() =>
                {
                    var row = vm.DiskTreeRows.FirstOrDefault(r =>
                        string.Equals(r.FullPath, pathArg, StringComparison.OrdinalIgnoreCase)
                        && r.IsDirectoryRow);
                    return row is null ? null : vm.RescanDiskTreeRowCommand.ExecuteAsync(row);
                });
                if (rescanTask is null)
                {
                    actionOk = false;
                    error = $"Visible directory row not found for '{pathArg}'.";
                }
                else
                {
                    await rescanTask;
                }
                break;
            }

            case "inspect_menu":
            {
                var targetKey = !string.IsNullOrWhiteSpace(rowKeyArg) ? rowKeyArg : pathArg;
                await OnUiAsync(() =>
                {
                    var row = string.IsNullOrWhiteSpace(targetKey)
                        ? vm.SelectedDiskTreeRow
                        : vm.DiskTreeRows.FirstOrDefault(r =>
                            string.Equals(r.RowKey, targetKey, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(r.FullPath, targetKey, StringComparison.OrdinalIgnoreCase));
                    if (row is null)
                    {
                        actionOk = false;
                        error = "Target row not found for inspect_menu.";
                        return false;
                    }

                    var flyout = Views.DiskTreeContextMenuBuilder.BuildRowMenu(row, vm, win);
                    var items = new JsonArray();
                    foreach (var item in flyout.Items)
                    {
                        if (item is MenuItem mi)
                        {
                            items.Add(new JsonObject
                            {
                                ["id"] = mi.Tag?.ToString() ?? "",
                                ["header"] = mi.Header?.ToString() ?? "",
                                ["isEnabled"] = mi.IsEnabled,
                            });
                        }
                    }
                    extra["rowKey"] = row.RowKey;
                    extra["menuItems"] = items;
                    return true;
                });
                break;
            }

            case "copy_path":
            {
                var target = !string.IsNullOrWhiteSpace(pathArg) ? pathArg : await OnUiAsync(() => vm.SelectedDiskTreeRow?.FullPath);
                if (string.IsNullOrWhiteSpace(target))
                    return ToolText("No path to copy.", isError: true);
                actionOk = await await OnUiAsync(() => vm.CopyTextPathAsync(target));
                extra["copiedPath"] = target;
                break;
            }

            case "jump_parent":
                actionOk = await OnUiAsync(() =>
                {
                    var row = !string.IsNullOrWhiteSpace(pathArg)
                        ? vm.DiskTreeRows.FirstOrDefault(r => string.Equals(r.FullPath, pathArg, StringComparison.OrdinalIgnoreCase))
                        : vm.SelectedDiskTreeRow;
                    return row is not null && vm.JumpToParentDiskTreeRowCore(row);
                });
                break;

            default:
                return ToolText($"Unknown action '{action}'.", isError: true);
        }

        var snapshot = await OnUiAsync(() => new JsonObject
        {
            ["action"] = action,
            ["ok"] = actionOk,
            ["error"] = error,
            ["details"] = extra,
            ["window"] = BuildDriveWindowSnapshot(win, includeRows: true, rowLimit: 40),
        });
        return ToolText(snapshot.ToJsonString(), isError: !actionOk);
    }

    private static Task<JsonObject> DiskSpaceTreeCloseWindowAsync(JsonObject args) => OnUiAsync(() =>
    {
        var driveArg = args["drive"]?.GetValue<string>();
        var closeAll = args["all"]?.GetValue<bool>() ?? false;
        var mainWin = RequireMainWindow();

        if (!closeAll && string.IsNullOrWhiteSpace(driveArg))
            return ToolText("Specify 'drive' or set all=true.", isError: true);

        var closed = new JsonArray();
        var scanningBefore = new JsonObject();

        if (closeAll)
        {
            foreach (var win in mainWin.GetOpenDiskSpaceAnalysisWindows())
            {
                var root = win.ViewModel.DriveRoot;
                scanningBefore[root] = win.ViewModel.IsDiskTreeScanning;
                closed.Add(root);
            }
            mainWin.CloseAllDiskSpaceAnalysisWindows();
        }
        else
        {
            var win = mainWin.TryGetDiskSpaceAnalysisWindow(driveArg!);
            if (win is null)
                return ToolText($"No open Space Analysis window for drive '{driveArg}'.", isError: true);
            var root = win.ViewModel.DriveRoot;
            scanningBefore[root] = win.ViewModel.IsDiskTreeScanning;
            mainWin.CloseDiskSpaceAnalysisWindow(root);
            closed.Add(root);
        }

        var result = new JsonObject
        {
            ["closedDrives"] = closed,
            ["wasScanningBeforeClose"] = scanningBefore,
            ["remainingWindowCount"] = mainWin.GetOpenDiskSpaceAnalysisWindows().Count,
        };
        return ToolText(result.ToJsonString());
    });

    private static JsonObject BuildMainWindowDiskTreeSnapshot(MainViewModel vm) => new()
    {
        ["selectedTabIndex"] = vm.SelectedTabIndex,
        ["subView"] = vm.DiskSpaceSubView.ToString(),
        ["rootPath"] = vm.DiskTreeIndex.RootPath,
        ["isScanning"] = vm.IsDiskTreeScanning,
        ["hasData"] = vm.HasDiskTreeData,
        ["engine"] = vm.DiskTreeIndex.Engine.ToString(),
        ["rowCount"] = vm.DiskTreeRows.Count,
        ["relocatedCount"] = vm.DiskTreeRelocatedCount,
        ["selectedRowPath"] = vm.SelectedDiskTreeRow?.FullPath ?? "",
        ["searchText"] = vm.SearchText,
        ["hideSmallItems"] = vm.HideSmallDiskTreeItems,
        ["summaryCaption"] = vm.DiskTreeSummaryCaption,
    };

    private static JsonObject BuildDriveWindowSnapshot(
        Views.DiskSpaceAnalysisWindow win,
        bool includeRows,
        int rowLimit
    )
    {
        var vm = win.ViewModel;
        var crumbs = new JsonArray();
        foreach (var c in vm.DiskTreeBreadcrumbs)
            crumbs.Add(c.FullPath);

        var obj = new JsonObject
        {
            ["driveRoot"] = vm.DriveRoot,
            ["driveLetter"] = vm.DriveLetter,
            ["title"] = win.Title ?? "",
            ["isVisible"] = win.IsVisible,
            ["windowState"] = win.WindowState.ToString(),
            ["width"] = Math.Round(win.ClientSize.Width, 1),
            ["height"] = Math.Round(win.ClientSize.Height, 1),
            ["isScanning"] = vm.IsDiskTreeScanning,
            ["hasData"] = vm.HasDiskTreeData,
            ["engine"] = vm.DiskTreeIndex.Engine.ToString(),
            ["indexedBytes"] = vm.DiskTreeIndex.Root?.SizeBytes ?? 0,
            ["totalDirectories"] = vm.DiskTreeIndex.Root?.SubtreeDirCount ?? 0,
            ["totalFiles"] = vm.DiskTreeIndex.Root?.SubtreeFileCount ?? 0,
            ["rowCount"] = vm.DiskTreeRows.Count,
            ["relocatedCount"] = vm.DiskTreeRelocatedCount,
            ["selectedRowPath"] = vm.SelectedDiskTreeRow?.FullPath ?? "",
            ["selectedRowKey"] = vm.SelectedDiskTreeRow?.RowKey ?? "",
            ["searchText"] = vm.SearchText,
            ["hideSmallItems"] = vm.HideSmallDiskTreeItems,
            ["supportsRelocation"] = vm.SupportsRelocation,
            ["targetDriveCount"] = vm.DiskTreeTargetDrives.Count,
            ["selectedTargetDrive"] = vm.SelectedDiskTreeTargetDrive?.Root ?? "",
            ["driveUsageText"] = vm.DriveUsageText,
            ["summaryCaption"] = vm.DiskTreeSummaryCaption,
            ["statusText"] = vm.StatusText,
            ["quickJumpCount"] = vm.DiskTreeQuickJumpItems.Count,
            ["breadcrumbs"] = crumbs,
        };

        if (includeRows)
        {
            var rows = new JsonArray();
            foreach (var r in vm.DiskTreeRows.Take(rowLimit))
            {
                rows.Add(new JsonObject
                {
                    ["rowKey"] = r.RowKey,
                    ["kind"] = r.Kind.ToString(),
                    ["displayName"] = r.DisplayName,
                    ["fullPath"] = r.FullPath,
                    ["depth"] = r.Depth,
                    ["sizeBytes"] = r.SizeBytes,
                    ["isExpanded"] = r.IsExpanded,
                    ["isSelected"] = r.IsSelected,
                    ["canExpand"] = r.CanExpand,
                    ["canRelocate"] = r.CanRelocate,
                    ["canRestore"] = r.CanRestore,
                    ["canDelete"] = r.CanDelete,
                    ["isRelocatedJunction"] = r.IsRelocatedJunction,
                    ["statusText"] = r.StatusText,
                });
            }
            obj["rows"] = rows;
        }

        return obj;
    }

    private static async Task<JsonObject> DiskSpaceTreePreviewAsync(JsonObject args)
    {
        var target = (args["target"]?.GetValue<string>() ?? "tree_view").Trim().ToLowerInvariant();
        var themeArg = args["theme"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var langArg = args["language"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        var widthArg = args["width"]?.GetValue<double>();
        var expandFiles = args["expand_files"]?.GetValue<bool>() ?? false;
        var useSynthetic = args["use_synthetic"]?.GetValue<bool>() ?? false;

        var (bytes, _, summary) = await await OnUiAsync(() =>
            DiskSpaceTreeUiProbe.RenderPreviewAsync(
                RequireMainWindow(),
                RequireMainVm(),
                target,
                themeArg,
                langArg,
                widthArg,
                expandFiles,
                useSynthetic));

        return new JsonObject
        {
            ["content"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = summary,
                },
                new JsonObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(bytes),
                    ["mimeType"] = "image/png",
                }),
        };
    }

    #endregion

    #region Startup

    private static async Task<JsonObject> StartupItemsAsync(JsonObject args)
    {
        var kind = args["kind"]?.GetValue<string>();
        var onlyPending = args["only_pending"]?.GetValue<bool>() ?? false;
        var includeHidden = args["include_hidden"]?.GetValue<bool>() ?? false;
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 200, 1, 2000);

        // Start the scan on the UI thread but wait off it: the UI invoker has a short timeout.
        var scan = await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync());
        var timedOut = await WaitWithTimeoutAsync(scan, TimeSpan.FromSeconds(300));

        var text = await OnUiAsync(() =>
            DescribeStartupItems(RequireMainVm(), kind, onlyPending, includeHidden, limit));
        return ToolText(
            (timedOut ? "TIMED OUT waiting for the first scan; it keeps running.\n" : "") + text,
            timedOut);
    }

    private static async Task<JsonObject> StartupScanAsync(JsonObject args)
    {
        var timeout = TimeSpan.FromSeconds(
            Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 300, 1, 3600));

        var scan = await OnUiAsync(() => RequireMainVm().ScanStartupCommand.ExecuteAsync(null));
        var timedOut = await WaitWithTimeoutAsync(scan, timeout);

        var text = await OnUiAsync(() =>
            DescribeStartupItems(RequireMainVm(), null, false, false, 200));
        return ToolText(
            (timedOut ? "TIMED OUT waiting for the scan; it keeps running.\n" : "") + text,
            timedOut);
    }

    private static async Task<JsonObject> StartupDecideAsync(JsonObject args)
    {
        var key = args["key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
            return ToolText("'key' is required.", isError: true);

        var decisionText = args["decision"]?.GetValue<string>() ?? "";
        StartupDecision decision;
        switch (decisionText.ToLowerInvariant())
        {
            case "allow":
                decision = StartupDecision.Allow;
                break;
            case "deny":
                decision = StartupDecision.Deny;
                break;
            default:
                return ToolText("'decision' must be allow or deny.", isError: true);
        }

        await (await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync()));

        var work = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            var item = vm.StartupItems.FirstOrDefault(i =>
                string.Equals(i.Key, key, StringComparison.Ordinal));
            if (item is null)
                return (Task.CompletedTask, (StartupItem?)null);

            var command = decision == StartupDecision.Allow
                ? vm.AllowStartupItemCommand
                : vm.DenyStartupItemCommand;
            return (command.ExecuteAsync(item), item);
        });

        if (work.Item2 is null)
            return ToolText($"No startup item with key '{key}'.", isError: true);

        await work.Item1;

        var text = await OnUiAsync(() => DescribeStartupItem(work.Item2!));
        return ToolText(text);
    }

    private static async Task<JsonObject> StartupDeleteAsync(JsonObject args)
    {
        var key = args["key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
            return ToolText("'key' is required.", isError: true);

        await (await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync()));

        var (work, item, validationError) = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            var found = vm.StartupItems.FirstOrDefault(i =>
                string.Equals(i.Key, key, StringComparison.Ordinal));
            if (found is null)
                return ((Task<bool>?)null, (StartupItem?)null, $"No startup item with key '{key}'.");

            if (!found.CanDelete)
                return ((Task<bool>?)null, found,
                    $"Startup item '{found.Name}' cannot be deleted (orphaned={found.IsOrphaned}, canDelete={found.CanDelete}).");

            return (vm.DeleteStartupItemForDebugAsync(found), found, (string?)null);
        });

        if (validationError is not null || work is null || item is null)
            return ToolText(validationError ?? $"No startup item with key '{key}'.", isError: true);

        var deleted = await work;
        var summary = await OnUiAsync(() =>
            $"deleted={deleted}\n"
            + $"name={item.Name}\n"
            + $"kind={item.Kind}\n"
            + $"warning={item.WarningMessage ?? ""}\n"
            + $"error={item.ErrorMessage ?? ""}\n"
            + $"remainingTotal={RequireMainVm().StartupTotalCount}");
        return ToolText(summary, !deleted);
    }

    private static async Task<JsonObject> StartupRunOnceAndDeleteAsync(JsonObject args)
    {
        var key = args["key"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(key))
            return ToolText("'key' is required.", isError: true);

        await (await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync()));

        var (work, item, validationError) = await OnUiAsync(() =>
        {
            var vm = RequireMainVm();
            var found = vm.StartupItems.FirstOrDefault(i =>
                string.Equals(i.Key, key, StringComparison.Ordinal));
            if (found is null)
                return ((Task<bool>?)null, (StartupItem?)null, $"No startup item with key '{key}'.");

            if (!found.CanRunOnceAndDelete)
                return ((Task<bool>?)null, found,
                    $"Startup item '{found.Name}' cannot be run and deleted (kind={found.Kind}, orphaned={found.IsOrphaned}, canRunOnceAndDelete={found.CanRunOnceAndDelete}).");

            return (vm.RunOnceAndDeleteStartupItemForDebugAsync(found), found, (string?)null);
        });

        if (validationError is not null || work is null || item is null)
            return ToolText(validationError ?? $"No startup item with key '{key}'.", isError: true);

        var ok = await work;
        var summary = await OnUiAsync(() =>
            $"ranAndDeleted={ok}\n"
            + $"name={item.Name}\n"
            + $"kind={item.Kind}\n"
            + $"error={item.ErrorMessage ?? ""}\n"
            + $"remainingTotal={RequireMainVm().StartupTotalCount}");
        return ToolText(summary, !ok);
    }

    private static async Task<JsonObject> StartupEnforceAsync(JsonObject args)
    {
        var timeout = TimeSpan.FromSeconds(
            Math.Clamp(args["timeout_seconds"]?.GetValue<int>() ?? 600, 1, 3600));

        await (await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync()));

        var before = await OnUiAsync(() =>
            RequireMainVm().StartupItems.Count(item => item.NeedsEnforcement));

        var work = await OnUiAsync(() => RequireMainVm().EnforceStartupDecisionsForDebugAsync());
        var timedOut = await WaitWithTimeoutAsync(work, timeout);

        var after = await OnUiAsync(() =>
            RequireMainVm().StartupItems.Count(item => item.NeedsEnforcement));
        var text = await OnUiAsync(() =>
            DescribeStartupItems(RequireMainVm(), null, false, false, 200));

        return ToolText(
            (timedOut ? "TIMED OUT; the work keeps running.\n" : "")
                + $"neededEnforcementBefore={before}\nneededEnforcementAfter={after}\n\n"
                + text,
            timedOut);
    }

    private static async Task<JsonObject> StartupBaselineAsync(JsonObject _)
    {
        await (await OnUiAsync(() => RequireMainVm().EnsureStartupItemsAsync()));

        var items = await OnUiAsync(() => RequireMainVm().StartupItems.ToList());
        var recorded = await Task.Run(() => StartupItemManager.AcceptBaseline(items));

        await OnUiAsync(() =>
        {
            RequireMainVm().RefreshStartupAfterLedgerChangeForDebug();
            return true;
        });

        return ToolText(
            $"recorded={recorded}\nledgerEntries={StartupDecisionStore.Count}\n"
            + $"epoch={StartupDecisionStore.Epoch}");
    }

    private static async Task<JsonObject> StartupLedgerAsync(JsonObject args)
    {
        var includeEntries = args["entries"]?.GetValue<bool>() ?? false;
        var reload = args["reload"]?.GetValue<bool>() ?? false;
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 100, 1, 2000);

        bool? reloadedChanged = null;
        if (reload)
        {
            reloadedChanged = StartupDecisionStore.Reload(notify: false);
            await OnUiAsync(() =>
            {
                RequireMainVm().RefreshStartupAfterLedgerChangeForDebug();
                return true;
            });
        }

        var loadedFiles = StartupDecisionStore.LoadedFiles;
        var sb = new StringBuilder();
        sb.AppendLine($"machine={StartupDecisionStore.MachineName}");
        sb.AppendLine($"dir={StartupDecisionStore.ShardsDir}");
        sb.AppendLine($"dirExists={Directory.Exists(StartupDecisionStore.ShardsDir)}");
        sb.AppendLine($"file={StartupDecisionStore.FilePath}");
        sb.AppendLine($"exists={File.Exists(StartupDecisionStore.FilePath)}");
        sb.AppendLine($"legacyFile={StartupDecisionStore.LegacyFilePath}");
        sb.AppendLine($"legacyExists={File.Exists(StartupDecisionStore.LegacyFilePath)}");
        sb.AppendLine($"loadedFiles={loadedFiles.Count}");
        foreach (var file in loadedFiles)
            sb.AppendLine($"  - {file}");
        if (reloadedChanged is { } changed)
            sb.AppendLine($"reloadedChanged={changed}");
        sb.AppendLine($"epoch={StartupDecisionStore.Epoch}");
        sb.AppendLine($"clock={StartupDecisionStore.Clock}");
        sb.AppendLine($"entries={StartupDecisionStore.Count}");
        sb.AppendLine($"writesBlocked={StartupDecisionStore.IsPoisoned}");
        if (StartupDecisionStore.PoisonReason is { } reason)
            sb.AppendLine($"blockedReason={reason}");
        sb.AppendLine($"lastSavedUtc={StartupDecisionStore.LastSavedUtc:u}");
        if (StartupDecisionStore.LastSaveError is { } saveError)
            sb.AppendLine($"lastSaveError={saveError}");
        sb.AppendLine($"processUser={ErrorInfo.ProcessUser} elevated={ErrorInfo.IsElevated} sessionUser={ErrorInfo.SessionUser} runsAsAnotherUser={ErrorInfo.RunsAsAnotherUser}");
        sb.AppendLine($"baselineTaken={StartupLocalState.HasBaseline}");

        if (includeEntries)
        {
            sb.AppendLine();
            foreach (var (key, entry) in StartupDecisionStore.Snapshot()
                         .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                         .Take(limit))
            {
                sb.AppendLine(
                    $"{entry.Decision,-5} clock={entry.Clock,-14} on={entry.Machine} "
                    + $"at={entry.DecidedAtUtc:u} key={key}");
            }
        }

        return ToolText(sb.ToString());
    }

    private static string DescribeStartupItems(
        MainViewModel vm,
        string? kind,
        bool onlyPending,
        bool includeHidden,
        int limit)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"scanning={vm.IsStartupScanning} busy={vm.IsStartupBusy}");
        sb.AppendLine($"baselinePending={vm.IsStartupBaselinePending}");
        sb.AppendLine($"ledgerEntries={StartupDecisionStore.Count} epoch={StartupDecisionStore.Epoch} "
            + $"writesBlocked={StartupDecisionStore.IsPoisoned}");
        sb.AppendLine($"summary={vm.StartupSummaryText} (orphaned={vm.StartupOrphanedCount}, deletableOrphaned={vm.StartupDeletableOrphanedCount})");
        if (vm.HasStartupWarning)
            sb.AppendLine($"warning={vm.StartupWarningText}");
        sb.AppendLine($"diagnostics={vm.StartupDiagnosticsText}");
        sb.AppendLine($"filters: showWindows={vm.ShowWindowsStartupEntries} "
            + $"hideMicrosoft={vm.HideMicrosoftStartupEntries} "
            + $"onlyPending={vm.ShowOnlyPendingStartupItems} "
            + $"onlyOrphaned={vm.ShowOnlyOrphanedStartupItems} "
            + $"autoEnforce={vm.AutoEnforceStartupDecisions}");
        sb.AppendLine();

        var items = (includeHidden ? vm.StartupItems : vm.VisibleStartupItems).ToList();

        if (!string.IsNullOrWhiteSpace(kind))
            items = items
                .Where(item => string.Equals(item.Kind.ToString(), kind, StringComparison.OrdinalIgnoreCase))
                .ToList();
        if (onlyPending)
            items = items.Where(item => item.IsPending).ToList();

        sb.AppendLine($"total={items.Count}");
        foreach (var group in items.GroupBy(item => item.Kind).OrderBy(g => g.Key))
            sb.AppendLine($"  {group.Key}: {group.Count()} "
                + $"(pending {group.Count(i => i.IsPending)}, "
                + $"needsEnforcement {group.Count(i => i.NeedsEnforcement)})");
        sb.AppendLine();

        foreach (var item in items.Take(limit))
            sb.AppendLine(DescribeStartupItem(item));

        if (items.Count > limit)
            sb.AppendLine($"... {items.Count - limit} more (raise 'limit' to see them)");

        return sb.ToString();
    }

    private static string DescribeStartupItem(StartupItem item)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[{item.Kind}] {item.DisplayName}");
        sb.AppendLine($"  name={item.Name}");
        sb.AppendLine($"  key={item.Key}");
        if (item.LooseKey.Length > 0)
            sb.AppendLine($"  looseKey={item.LooseKey}");
        sb.AppendLine($"  location={item.Location}");
        sb.AppendLine($"  imagePath={item.ImagePath}");
        if (item.Command.Length > 0)
            sb.AppendLine($"  command={item.Command}");
        sb.AppendLine($"  signer={item.SignerKind} publisher={item.Publisher ?? "(none)"}");
        sb.AppendLine($"  enabled={item.IsEnabled} canToggle={item.CanToggle} orphaned={item.IsOrphaned} canDelete={item.CanDelete} canRunOnceAndDelete={item.CanRunOnceAndDelete}");
        if (item.Kind == StartupItemKind.Driver)
        {
            var start = (int?)new WindowsService(item.Name).GetStartModeFromRegistry();
            var highRiskDelete = item.DeleteTarget is ServiceDeleteTarget { RequiresHighRiskBootDriverConfirmation: true };
            sb.AppendLine($"  start={start} bootCritical={start is 0 or 1} protected={!item.CanToggle} readOnlyReason={item.ReadOnlyReasonKey ?? ""} highRiskDelete={highRiskDelete}");
            if (start == 4)
                sb.AppendLine($"  restoreStart={StartupLocalState.RecallServiceStart(item.Name)}");
        }
        else if (item.Kind == StartupItemKind.Service)
        {
            var launchProtected = ServiceRegistryScanner.ReadLaunchProtectedRaw(item.Name);
            if (launchProtected > 0)
                sb.AppendLine($"  launchProtected={ServiceRegistryScanner.DescribeLaunchProtected(launchProtected)}");
        }
        sb.AppendLine($"  applying={item.IsApplying} deleting={item.IsDeleting} runningOnce={item.IsRunningOnce} canChoose={item.CanChoose} canDeleteNow={item.CanDeleteNow} canRunOnceAndDeleteNow={item.CanRunOnceAndDeleteNow}");
        if (item.IsScheduledTask)
        {
            sb.AppendLine($"  taskEnabled={item.IsEnabled} taskEnabledText={item.TaskEnabledText}");
            if (item.HasTaskTriggers)
                sb.AppendLine($"  taskTriggers({item.TaskTriggers.Count})={item.TaskTriggersText}");
        }
        if (item.IsService)
        {
            sb.AppendLine($"  serviceStartMode={item.ServiceStartMode} delayed={item.ServiceDelayedAutoStart} trigger={item.ServiceTriggerStart} startModeText={item.ServiceStartModeText}");
            sb.AppendLine($"  serviceRunState={item.ServiceRunState} runStateText={item.ServiceRunStateText}");
        }
        sb.AppendLine($"  decision={(item.Decision?.ToString() ?? "pending")} "
            + $"source={item.DecisionSource} compliant={item.IsCompliant} "
            + $"needsEnforcement={item.NeedsEnforcement}");
        if (item.DecidedOnMachine is { } machine)
            sb.AppendLine($"  decidedOn={machine} at={item.DecidedAtUtc:u}");
        if (item.HookPoints.Count > 0)
            sb.AppendLine($"  hooks({item.HookPoints.Count})={item.HookPointsText}");
        if (item.Handles.Count > 0)
            sb.AppendLine($"  handles={string.Join(", ", item.Handles)}");
        if (item.ErrorMessage is { } error)
            sb.AppendLine($"  error={error}");
        if (item.HasErrorText)
            sb.AppendLine($"  errorText={item.ErrorText.Replace("\n", "\n    ")}");
        if (item.WarningMessage is { } warning)
            sb.AppendLine($"  warning={warning}");
        sb.AppendLine($"  status={item.StatusText}");
        return sb.ToString();
    }

    #endregion
}
