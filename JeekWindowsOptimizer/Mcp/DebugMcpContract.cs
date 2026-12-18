using System.Text.Json.Nodes;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// The unified AOT-safe MCP tool contract. Every tool the host serves must appear
/// here — a tool missing from this list is invisible to clients.
/// </summary>
public static class DebugMcpContract
{
    public static JsonArray BuildToolList() => new(
        Tool("ai_status", "Read assistant window, provider, mode, session, permissions and association.", new()),
        Tool("ai_list_agents", "Refresh local agent availability and supported launch modes.", new()),
        Tool("ai_open_settings", "Show agent preferences without launching a client.", new()),
        Tool("ai_close_settings", "Close agent preferences.", new()),
        Tool("ai_open", "Open the non-modal AI assistant without starting a session.", new()),
        Tool("ai_close", "Hide the assistant respecting the keep-session setting.", new()),
        Tool("ai_stop", "Stop only the embedded agent.", new()),
        Tool("ai_config_probe", "Check isolated agent overrides, fallback, DeepSeek Harness and GameBuddy support.", new()),
        Tool("ai_workspace_probe", "Verify workspace files in an isolated temporary directory.", new()),
        Tool("ai_entry_probe", "Exercise one-click launch, reuse, preferences and card drafts using only simulated agents.", new()),
        Tool("ai_session_probe", "Exercise the embedded terminal with an isolated echo session and a local ConPTY round trip and exit.", new()),
        Tool("assistant_get_context", "Read the latest linked item snapshot, or hasContext=false.", new()),
        Tool("assistant_locate_item", "Locate a card in the main window.", new()
            {
                ["kind"] = Prop("string", "optimization, antivirus, personal, cleanup, hibernation, relocation, startup or tool"),
                ["id"] = Prop("string", "NameKey from optimization_items, disk_space_items or tool_items, or key from startup_items.")
            }, ["kind", "id"]),
        Tool("ai_prepare_question", "Link a card and prepare a localized draft without sending it.", new()
            {
                ["kind"] = Prop("string", "optimization, antivirus, personal, cleanup, hibernation, relocation, startup or tool"),
                ["id"] = Prop("string", "NameKey from optimization_items, disk_space_items or tool_items, or key from startup_items.")
            }, ["kind", "id"]),
        Tool("describe",
            "Overview of the running app: instance, windows, paths, and log file. Start here.",
            new()),
        Tool("visual_tree", "Dump the visual tree below the main window or a named control ('#Name').",
            new()
            {
                ["path"] = Prop("string", "Starting Visual ('MainWindow' or '#ControlName'; default 'MainWindow')."),
                ["max_depth"] = Prop("integer", "Maximum depth (default 12)."),
            }),
        Tool("screenshot", "Render the main window to PNG, optionally previewing a theme, width, or hovered card state without persisting changes.",
            new()
            {
                ["theme"] = Prop("string", "Optional temporary theme override: dark | light."),
                ["hover_card_index"] = Prop("integer", "Optional 0-based visible card index to render in hover state."),
                ["width"] = Prop("integer", "Optional temporary window width (920-2400)."),
            }),
        Tool("select_tab", "Switch the main window to a tab, e.g. before a screenshot.",
            new()
            {
                ["index"] = Prop("integer", "Tab index, 0-5 (4 = Startup)."),
            }, ["index"]),
        Tool("read_logs", "Read the current app log tail.",
            new()
            {
                ["lines"] = Prop("integer", "Lines, 1-2000 (default 200)."),
                ["filter"] = Prop("string", "Case-insensitive filter."),
            }),
        Tool("defender_status",
            "Read the effective Defender tamper-protection state, real-time scanning state, its runtime source, the registry fallback, and the tamper-protected Defender optimization item states.",
            new()),
        Tool("defender_tamper_probe",
            "Run isolated regression checks for Defender Tamper Protection gating (status matrix, HKCU scratch detection, interactive cancel/retry/success, revert, batching guard, manual settings open + recheck, and live item verification). Does not modify real Defender settings.",
            new()),
        Tool("optimization_items",
            "List the optimization groups and items with their optimized/checked state.",
            new()
            {
                ["category"] = Prop("string", "Optional tab filter: Optimizing | Antivirus | Personal."),
                ["only_not_optimized"] = Prop("boolean", "Only list items that are not optimized (default false)."),
            }),
        Tool("optimization_groups_probe",
            "Verify optimization group ordering, EN/ZH localization, zero legacy 'System' optimization groups, and zero duplicate item keys across all tabs.",
            new()),
        Tool("localization_probe",
            "Validate EN/ZH translations, format strings, data tables, dynamic item keys and visible UI text without changing the active language.", new()),
        Tool("catalog_reload_probe",
            "Reload the optimization and tool catalogs twice and verify their item keys remain identical.", new()),
        Tool("optimization_init_timings",
            "Startup detection timings: total, data load, battery check, detection phase, the Microsoft Store package snapshot (runs alongside), and each item's Initialize() duration, slowest first.",
            new()
            {
                ["top"] = Prop("integer", "Number of slowest items to list, 1-1000 (default 30)."),
            }),
        Tool("optimization_refresh",
            "Re-read all optimization item states and the Store package snapshot via the UI refresh command. "
                + "Returns busy/unavailable if disabled; otherwise waits for completion. Does not apply optimizations.",
            new()),
        Tool("tool_launch_probe", "Test tool launch feedback, pointer movement across the card and Ask AI, layout stability, re-entry, readiness, timeout and failures in an isolated window without moving the desktop cursor.", new()),
        Tool("tool_items",
            "List the Tools tab's groups and items (every loaded tool, including ones hidden by the search filter) with execution kind, availability, whether the icon has loaded, and target. Optional tools whose files are missing are not loaded.",
            new()),
        Tool("store_package_probe",
            "Read-only: for one Store package name, whether the startup snapshot and a live check count it as installed "
                + "for the current user, plus every account's install state and any provisioned copy for context.",
            new() { ["name"] = Prop("string", "Package name, e.g. Microsoft.Copilot.") }, ["name"]),
        Tool("time_sync_status",
            "Read Windows Time (W32Time) sync state: service start mode, trigger count, NTP Type, NtpClient, and the matching optimization item.",
            new()),
        Tool("hardware_power_status",
            "Read active power scheme, live AC values/defaults for desktop hardware power-saving items (PCIe ASPM, USB, AHCI, NVMe, wireless, disk idle), physical wired Ethernet adapter PnPCapabilities/NDI power params, and matching optimization items.",
            new()),
        Tool("hardware_power_probe",
            "Run isolated HKCU regression checks for EthernetPowerManagement (physical Intel/Realtek adapters, Wi-Fi/virtual exclusion, bit preservation, revert). With include_live_power_plan_toggle=true, also toggles every registered PowerPlanSettingItem and restores exact original AC values.",
            new()
            {
                ["include_live_power_plan_toggle"] = Prop("boolean", "Also toggle live power-plan items on the active scheme and restore exact original AC values (default false)."),
            }),
        Tool("vbs_status",
            "Read live Virtualization-Based Security (VBS), Credential Guard, HVCI, and BCD hypervisorlaunchtype state, including CIM runtime checks when needed and the DisableVbsItem state.",
            new()),
        Tool("vbs_probe",
            "Run isolated regression checks for DisableVbsItem registration, BCD parsing, missing launch option runtime checks, and HKCU/mock-BCD optimize/revert behavior without modifying real VBS or BCD settings.",
            new()),
        Tool("ntfs_optimization_status",
            "Read the 4 NTFS optimization items (DisableLastAccess, 8.3 short names, TRIM, metadata cache) along with their raw FileSystem registry values and fsutil behavior query output.",
            new()),
        Tool("ntfs_optimization_probe",
            "Run isolated HKCU regression checks for NTFS optimization items. With include_live_toggle=true, toggles all 4 live NTFS items and restores exact original registry state.",
            new()
            {
                ["include_live_toggle"] = Prop("boolean", "Also toggle the 4 live NTFS items and restore exact original registry values (default false)."),
            }),
        Tool("network_performance_status",
            "Read the network/memory/prefetch/ActionCenterDeferralTask optimization items along with live registry values, matched SoftLanding tasks, and tunable physical NIC low-latency parameters.",
            new()),
        Tool("network_performance_probe",
            "Run isolated regression checks for NetworkThrottlingIndex (0xFFFFFFFF), EnablePrefetcher, DisablePagingExecutive, wildcard ActionCenterDeferralTask + SDDL, and NetworkAdapterLatencyManagement. Optionally run live toggles and restore exact original state.",
            new()
            {
                ["include_live_toggle"] = Prop("boolean", "Also toggle live NetworkThrottling, Prefetcher, DisablePagingExecutive, and ActionCenterDeferralTask items and restore exact original state (default false)."),
                ["include_live_nic_toggle"] = Prop("boolean", "Also toggle live OptimizeNetworkAdapterLatencyItem (causes 1-2s network reinit) and restore exact original NIC values (default false)."),
            }),
        Tool("service_probe",
            "Report whether a Windows service exists and its start mode.",
            new() { ["name"] = Prop("string", "Service name.") }, ["name"]),
        Tool("service_item_probe",
            "Inspect a registered ServiceItem (category, group, target/default start modes, live service start mode) and optionally run a live toggle and exact revert.",
            new()
            {
                ["name_key"] = Prop("string", "Optimization item NameKey, e.g. SetHyperVVmmsServiceManualName."),
                ["include_live_toggle"] = Prop("boolean", "Toggle the ServiceItem live and verify exact restoration of original start mode (default false)."),
            }, ["name_key"]),
        Tool("service_delete",
            "Stop and remove a Windows service via WindowsService.Delete(). Destructive; debug surface only.",
            new() { ["name"] = Prop("string", "Service name.") }, ["name"]),
        Tool("driver_remove_probe",
            "Run DriverItem.RemoveProduct() over the given service names and driver paths and "
                + "report what could not be removed. Destructive (it attempts real deletion); debug surface only.",
            new()
            {
                ["services"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = Prop("string", "Service name."),
                    ["description"] = "Service names to stop and delete.",
                },
                ["paths"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = Prop("string", "Driver file or folder path (may contain * or ?)."),
                    ["description"] = "Driver paths to delete.",
                },
            }),
        Tool("das_edr_status",
            "Read the registered DasEdrItem UI state and live read-only MingYu / DAS EDR artifact detection summary across services, SafeBoot keys, and files/directories.",
            new()),
        Tool("das_edr_probe",
            "Run isolated regression tests for MingYu / DAS EDR: UI registration check, normal vs Safe Mode cleanup (verifying Winmgmt is stopped before deleting files in Safe Mode only), full cleanup in isolated temp/HKCU fixtures, and negative controls. Changes nothing on the real system.",
            new()),
        Tool("yuntian_edr_status",
            "Read the registered YunTianEdrItem UI state and live read-only YunTian artifact detection summary across processes, services, PnP devices, DriverStore packages, scheduled tasks, registry/firewall entries, and files.",
            new()),
        Tool("yuntian_edr_probe",
            "Run isolated regression tests for YunTian EDR: strict full-path process guard (matching msres\\SMSS.exe, svchost.exe, sysaid.exe while hard-blocking System32\\smss.exe & svchost.exe), real isolated process termination via QueryFullProcessImageNameW, Authenticode inspection, full handoff artifact Safe Mode cleanup in isolated temp/HKCU fixtures, and anti-false-positive negative controls. Changes nothing on the real system.",
            new()),
        Tool("group_navigation_probe", "Test actual routed navigation clicks and heading alignment, including repeat clicks, collapsed/filtered groups and a short final group. No cleanup or relocation is performed.", new()),
        Tool("ui_layout_probe", "Verify UI chrome stability (header/footer height invariant across all 6 tabs in Dark and Light themes), contextual optimization controls, and inline search behavior.", new()),
        Tool("disk_space_items",
            "List the Disk Space tab's items (cleanup and relocation) with status message, startup and disk first-scan flags, global scanning/busy state, scan/clean/move command availability, size, large-size (>= 1 GB) highlight flag, per-item state, checked flag, current location, target drives, and object paths. Creates the items if the tab has not been shown yet.",
            new()),
        Tool("virtual_disk_migration_probe", "Test WSL orchestration and real Docker disk copy/junction/restore against isolated temporary fixtures. Does not move installed distributions or Docker data.", new()),
        Tool("wsl_native_migration_probe", "Create a random temporary WSL 2 distribution, migrate it across two NTFS drives and back, verify its exported filesystem, then unregister only that fixture. Does not move user distributions.", new()),
        Tool("developer_cache_migration_probe", "Test dynamic discovery, native env-var/Maven relocation, internal symlink preservation, read-only files, file and working directory lock detection, switch failure attribution, and rollback for developer and game engine cache relocation against isolated temporary fixtures. Does not modify real user caches or environment variables.", new()),
        Tool("disk_space_tree_scan",
            "Scan the system drive (or an explicit root) into the directory tree space index using NTFS $MFT with Win32 parallel fallback, returning engine type, elapsed time, totals, relocated directory count, and top-level directory summary.",
            new()
            {
                ["root"] = Prop("string", "Optional root directory to scan (default: system drive, e.g. C:\\)."),
                ["force_win32"] = Prop("boolean", "Force the parallel Win32 fallback scanner instead of NTFS $MFT (default false)."),
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 120)."),
            }),
        Tool("disk_space_tree_list",
            "List child directories (and optionally lazily enumerated direct files) under a path in the disk space tree with sizes, percentages, file/dir counts, reparse/relocation targets, guard tier, and relocation route.",
            new()
            {
                ["path"] = Prop("string", "Directory path to list (default: current tree root / C:\\)."),
                ["include_files"] = Prop("boolean", "Include lazily enumerated direct files in this directory (default true)."),
                ["limit"] = Prop("integer", "Maximum entries to return, 1-1000 (default 100)."),
            }),
        Tool("disk_space_tree_plan",
            "Read-only dry-run planner for relocating, restoring, or permanently deleting a path: reports Tier 0/1/2 safety guard verdict, mapped target path, dedicated migrator route, space check, and active locking processes/services. Changes nothing.",
            new()
            {
                ["path"] = Prop("string", "Absolute file or directory path."),
                ["action"] = Prop("string", "relocate | restore | delete (default relocate)."),
                ["target_drive"] = Prop("string", "Target drive letter or root for relocate, e.g. D or D:\\."),
                ["junction_delete_mode"] = Prop("string", "For deleting a junction: link_only | link_and_target."),
                ["check_locks"] = Prop("boolean", "Run Restart Manager, running-process, and Windows service checks (default true)."),
            }, ["path"]),
        Tool("directory_relocation_probe",
            "Run isolated Stage 1 directory relocation & tree index regression checks in throwaway temporary folders without touching real user data or MachineSettings.",
            new()
            {
                ["scenario"] = Prop("string", "all (default) | path_rules | guard | unicode_junction | relocate_and_restore | cross_drive_or_retarget | locked_file | cancel_rollback | permanent_delete_and_junction_modes | tree_mft_and_refresh | queue_path_conflict"),
            }),
        Tool("directory_lock_probe",
            "Run isolated directory lock detection, process termination, Restart Manager attribution, critical-process guard, and Light/Dark EN/ZH DirectoryLockWindow UI checks using temporary directories and controlled child processes.",
            new()
            {
                ["scenario"] = Prop("string", "all (default) | file_handle_and_rm | cwd_lock_and_kill | critical_guard | ui_dialog"),
            }),
        Tool("disk_space_tree_action",
            "Execute a relocate, restore, or permanent delete operation on a directory/file through DiskSpaceOperationQueue with path conflict protection and O(Depth) tree refresh. Enforces Tier 0 blocks (unbypassable) and requires confirm=true (and confirm_high_risk=true for Tier 1). Destructive; debug surface only.",
            new()
            {
                ["path"] = Prop("string", "Absolute file or directory path."),
                ["action"] = Prop("string", "relocate | restore | delete"),
                ["target_drive"] = Prop("string", "Target drive letter or root for relocate, e.g. D or D:\\."),
                ["junction_delete_mode"] = Prop("string", "Required when deleting a junction: link_only | link_and_target."),
                ["confirm"] = Prop("boolean", "Must be true to execute the destructive operation."),
                ["confirm_high_risk"] = Prop("boolean", "Must be true when the path evaluates to Tier 1 HighRisk (default false)."),
                ["allow_junction_for_dedicated"] = Prop("boolean", "Allow Junction fallback for Docker, developer cache, or game engine cache paths instead of their dedicated migrator (default false; WSL never allows Junction)."),
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 1800)."),
            }, ["path", "action", "confirm"]),
        Tool("disk_space_select_subview",
            "Switch the Disk Space tab between 'cleanup' (Smart Cleanup & Migration) and 'tree' (Space Analysis), returning current sub-view state and visible row count.",
            new()
            {
                ["mode"] = Prop("string", "cleanup | tree"),
            }, ["mode"]),
        Tool("disk_space_tree_switch_timings",
            "Measure UI-thread stalls (DispatcherPriority.Input latency) and per-phase Space Analysis switch/load timings, optionally switching immediately to Disk Space -> Space Analysis (or a specific drive tab) and waiting until the tree is populated.",
            new()
            {
                ["switch_now"] = Prop("boolean", "Switch to Disk Space tab and Space Analysis sub-view (and optional drive tab) while monitoring UI stalls (default false)."),
                ["drive"] = Prop("string", "Optional drive letter or root to select as the active Space Analysis tab when switch_now=true, e.g. C or D."),
                ["wait_for_tree_ready"] = Prop("boolean", "Keep monitoring until HasDiskTreeData is true and scans finish (default true when switch_now=true)."),
                ["monitor_ms"] = Prop("integer", "Fixed monitoring duration in milliseconds when wait_for_tree_ready=false (default 0)."),
                ["timeout_seconds"] = Prop("integer", "Maximum seconds to wait when wait_for_tree_ready=true (default 15)."),
                ["clear_trace"] = Prop("boolean", "Clear previously recorded phase timings before running (default false)."),
            }),
        Tool("disk_space_tree_drives",
            "Refresh and list all ready local drives available as Space Analysis tabs inside the main window, including capacity, filesystem, relocation support, active selection, and per-tab scan state/progress.",
            new()),
        Tool("disk_space_tree_select_drive",
            "Switch to a drive tab inside the main window's Space Analysis page (all drives, including non-system drives, stay in-window with no popup windows). Optionally triggers first-visit scan and/or waits for scan completion.",
            new()
            {
                ["drive"] = Prop("string", "Drive letter or root, e.g. C, C:\\, D, or D:\\."),
                ["auto_scan"] = Prop("boolean", "Start scanning automatically when opening an unindexed drive tab for the first time (default true)."),
                ["wait_for_scan"] = Prop("boolean", "Wait until the drive tab's scan completes before returning (default false)."),
                ["timeout_seconds"] = Prop("integer", "Maximum seconds to wait when wait_for_scan=true (default 120)."),
            }, ["drive"]),
        Tool("disk_space_tree_tabs",
            "Inspect all in-window Space Analysis drive tabs (including C: and non-system drives), returning active drive, top-level window count, per-tab scan state/progress, totals, breadcrumbs, filters, selection, scroll offset, and optional flattened rows.",
            new()
            {
                ["drive"] = Prop("string", "Optional drive filter, e.g. C, D, or D:\\."),
                ["include_rows"] = Prop("boolean", "Include visible flattened tree rows for each tab (default false)."),
                ["row_limit"] = Prop("integer", "Maximum rows to include per tab when include_rows=true (1-200, default 30)."),
            }),
        Tool("disk_space_tree_tab_interact",
            "Interact with an in-window Space Analysis drive tab (C: or any non-system drive) to verify select, scan, cancel, wait_scan, navigate, expand/collapse, search, hide-small filter, keyboard navigation, subtree rescan, context menu, path copy, parent jump, or scroll offset.",
            new()
            {
                ["drive"] = Prop("string", "Drive letter or root of the tab, e.g. C, D, or D:\\."),
                ["action"] = Prop("string", "select | scan | cancel | wait_scan | navigate | toggle | collapse_all | search | hide_small | key | rescan_folder | inspect_menu | copy_path | jump_parent | set_scroll"),
                ["path"] = Prop("string", "Target path for navigate, toggle, rescan_folder, inspect_menu, copy_path, or jump_parent."),
                ["row_key"] = Prop("string", "Optional rowKey (e.g. D:\\|<files>) for toggle or inspect_menu."),
                ["query"] = Prop("string", "Search query for action=search (empty string clears search)."),
                ["enabled"] = Prop("boolean", "Boolean flag for action=hide_small."),
                ["expand"] = Prop("boolean", "Expand target folder for action=navigate (default true)."),
                ["key"] = Prop("string", "Key name for action=key: Up | Down | Left | Right | Enter | Space."),
                ["scroll_y"] = Prop("number", "Vertical scroll offset in pixels for action=set_scroll."),
                ["timeout_seconds"] = Prop("integer", "Timeout in seconds for wait_scan (default 120)."),
            }, ["drive", "action"]),
        Tool("disk_space_tree_ui_probe",
            "Run isolated UI verification for the Space Analysis tree view (VirtualizingStackPanel container bounding, expand/collapse, <Files> lazy bucket, Quick Jump, Breadcrumbs, Hide <10 MB, Search, keyboard nav, right-click & '...' shared context menus across all row kinds + sidebar relocated entries + safe jump actions, 12-drive wrapping, tree and breadcrumb scrollbar clearance, 920/1220/1400px responsive layout) and relocate/delete confirmation dialogs across zh/en and dark/light themes. Restores original state.",
            new()),
        Tool("disk_space_tree_preview",
            "Render side-effect-free PNG previews of the Space Analysis tree view or the relocate/permanent-delete confirmation dialogs under temporary theme, language, and width overrides, then restore original state.",
            new()
            {
                ["target"] = Prop("string", "tree_view | relocate_standard | relocate_high_risk | relocate_user_folder | relocate_wsl | relocate_dedicated | relocate_restore | relocate_retarget | delete_dir | delete_high_risk | delete_junction | delete_junction_target (default tree_view)."),
                ["theme"] = Prop("string", "Optional temporary theme override: dark | light."),
                ["language"] = Prop("string", "Optional temporary language override: zh | en."),
                ["width"] = Prop("integer", "Optional temporary window width for tree_view (920-2400)."),
                ["expand_files"] = Prop("boolean", "For tree_view: expand root <Files> bucket in the preview (default false)."),
                ["use_synthetic"] = Prop("boolean", "For tree_view: render an isolated synthetic tree with relocated/protected/large folders instead of the live window (default false)."),
            }),
        Tool("disk_space_cleanup_probe",
            "Run isolated cleanup regression checks in the app. Does not clean user data.",
            new() { ["scenario"] = Prop("string", "Scenario: accuracy | fast_file_ops | browser | nuget | user_dumps | queue | pause | progress | exit_guard | shadows | hibernation | drivers | graphics | installer_baseline | lcu | developer | ai_tools | app_caches | pnpm | selection | services | disk_cleanup | previous_installation | reserved_storage | search_index | virtual_disk_compact | docker_build_cache | mft | large_size | confirm_dialog | move_confirm_dialog.") }),
        Tool("disk_space_clean_confirm_preview",
            "Render the Disk Space cleanup confirmation dialog to PNG and return layout metrics without cleaning anything or persisting theme/language overrides.",
            new()
            {
                ["scenario"] = Prop("string", "Scenario: single | single_caution | routine_many | mixed_caution | current_checked (default mixed_caution)."),
                ["theme"] = Prop("string", "Optional temporary theme override: dark | light."),
                ["language"] = Prop("string", "Optional temporary language override: zh | en."),
            }),
        Tool("disk_space_move_confirm_preview",
            "Render the Disk Space relocation confirmation dialog to PNG and return layout metrics without moving anything or persisting theme/language overrides.",
            new()
            {
                ["scenario"] = Prop("string", "Scenario: single | single_caution | single_restore | batch_many | batch_caution (default batch_caution)."),
                ["theme"] = Prop("string", "Optional temporary theme override: dark | light."),
                ["language"] = Prop("string", "Optional temporary language override: zh | en."),
            }),
        Tool("disk_space_cleanup_control",
            "Control an active Disk Space cleanup in the operation queue: pause, resume, toggle_pause, or cancel.",
            new()
            {
                ["action"] = Prop("string", "pause | resume | toggle_pause | cancel"),
            }, ["action"]),
        Tool("disk_space_scan",
            "Run the Disk Space scan (all items in parallel) and wait for it, then return the item list.",
            new()
            {
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 600)."),
            }),
        Tool("disk_space_clean",
            "Queue the given cleanup items and wait for this request to finish. Destructive; debug surface only.",
            new()
            {
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = Prop("string", "Cleanup item NameKey, e.g. TempFilesCleanupName."),
                    ["description"] = "NameKeys of the cleanup items to run.",
                },
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 1800)."),
            }, ["items"]),
        Tool("disk_space_enqueue",
            "Enqueue one clean, move or restore operation and return immediately. Inspect disk_space_items for progress. No GUI confirmation; destructive, debug surface only.",
            new()
            {
                ["item"] = Prop("string", "Item NameKey."),
                ["action"] = Prop("string", "clean | move | restore"),
                ["drive"] = Prop("string", "For move: destination drive letter/root; defaults to the selected drive."),
            }, ["item", "action"]),
        Tool("disk_space_relocation_check",
            "Dry-run a relocation item against a drive: reports the current location, the computed target path, and the local validation verdict. Changes nothing.",
            new()
            {
                ["item"] = Prop("string", "Relocation item NameKey, e.g. DownloadsRelocationName."),
                ["drive"] = Prop("string", "Target drive letter or root, e.g. D or D:\\ (default: the item's selected drive)."),
            }, ["item"]),
        Tool("disk_space_relocate",
            "Perform a relocation without the GUI confirmation. Destructive; debug surface only. Pass 'drive' to move like the GUI does, or 'target_path' (user folders only) to redirect to an explicit folder, e.g. to move a folder back.",
            new()
            {
                ["item"] = Prop("string", "Relocation item NameKey."),
                ["drive"] = Prop("string", "Target drive letter or root (default: the item's selected drive)."),
                ["target_path"] = Prop("string", "User folders only: explicit target folder; overrides 'drive'."),
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 1800)."),
            }, ["item"]),
        Tool("disk_space_restore_default",
            "Move a relocation item back to its Windows default location (user profile folder, or automatic paging-file management) without the GUI confirmation. Destructive; debug surface only.",
            new()
            {
                ["item"] = Prop("string", "Relocation item NameKey."),
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 1800)."),
            }, ["item"]),
        Tool("startup_items",
            "List the Startup tab's items: kind, name, publisher and signature class, command, location, image path, whether the file is missing (orphaned), whether it can be deleted, "
                + "driver Start, bootCritical and protected flags, whether it runs at startup now, the remembered decision and where that decision was made. "
                + "Runs the scan first if the tab has not been visited yet.",
            new()
            {
                ["kind"] = Prop("string", "Optional filter: LogonRegistry | RunOnce | StartupFolder | ScheduledTask | ExplorerExtension | InternetExplorerExtension | Service | Driver."),
                ["only_pending"] = Prop("boolean", "Only entries with no recorded decision (default false)."),
                ["include_hidden"] = Prop("boolean", "Include entries the tab's filters hide, such as Windows components (default false)."),
                ["limit"] = Prop("integer", "Maximum rows to return, 1-2000 (default 200)."),
            }),
        Tool("startup_scan",
            "Re-run the startup scan and wait for it, then return the item list. Reads only; changes nothing.",
            new()
            {
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 300)."),
            }),
        Tool("startup_decide",
            "Record allow or deny for one entry and put it into effect immediately, exactly as the GUI "
                + "buttons do. Changes the system; debug surface only.",
            new()
            {
                ["key"] = Prop("string", "Ledger key from startup_items."),
                ["decision"] = Prop("string", "allow | deny"),
            }, ["key", "decision"]),
        Tool("startup_delete",
            "Permanently delete one orphaned startup entry (whose target file is missing) without the GUI confirmation. "
                + "Refuses healthy or protected entries. Changes the system; debug surface only.",
            new()
            {
                ["key"] = Prop("string", "Ledger key from startup_items."),
            }, ["key"]),
        Tool("startup_run_once_and_delete",
            "Execute one healthy RunOnce startup entry immediately and delete its registry value without the GUI confirmation. "
                + "Refuses non-RunOnce or orphaned entries. Changes the system; debug surface only.",
            new()
            {
                ["key"] = Prop("string", "Ledger key from startup_items."),
            }, ["key"]),
        Tool("startup_details_probe",
            "Run isolated end-to-end checks for RunOnce run-and-delete, scheduled task enabled/disabled status and trigger timing, "
                + "and system service startup mode and running status (including localization and ViewModel flow). "
                + "Cleans up all scratch fixtures and never touches real user startup entries or the decision ledger.",
            new()),
        Tool("startup_driver_probe",
            "Check driver ImagePath/ExpandPath boundary handling, boot/system driver hard-protection red lines vs orphaned deletion, and Boot/System persistence using temporary volatile registrations. Never loads a driver.",
            new()),
        Tool("startup_delete_probe",
            "Run isolated end-to-end deletion checks against temporary scratch fixtures (Run, RunOnce, Startup folder shortcut, "
                + "Scheduled Task, Service, orphaned Boot/System drivers inside/outside System32\\drivers, PPL/AccessDenied/1072 diagnostics, Explorer/IE extensions, existing-file safety guard, and ViewModel). "
                + "Cleans up all scratch fixtures and never touches real user startup entries or the decision ledger.",
            new()),
        Tool("startup_clean_missing_probe",
            "Run isolated checks for one-click cleanup of missing startup entries: command/path resolution and anti-false-positive rules "
                + "(quotes, spaces, env vars, PATHEXT, PATH, launchers, .lnk shortcuts, UWP/Store, URI/shell commands, UNC, device paths), "
                + "end-to-end HKCU scratch detection and batch cleanup, mixed outcome summaries, and confirmation dialog layout/interaction across light/dark themes and EN/ZH locales. "
                + "Cleans up all scratch fixtures and never touches real user startup entries.",
            new()),
        Tool("startup_enforce",
            "Turn off every entry that is denied but still runs, without the GUI confirmation. "
                + "Changes the system; debug surface only.",
            new()
            {
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 600)."),
            }),
        Tool("startup_baseline",
            "Record the current state of this machine as the decision baseline: what runs becomes allowed, "
                + "what is already off becomes denied. Writes decisions but changes nothing on the system.",
            new()),
        Tool("startup_ledger",
            "Inspect the sharded decision ledger: machine name, shards directory, own shard path, legacy file path, "
                + "loaded shard files, epoch, clock, entry count, whether writes are blocked, and optionally the raw entries.",
            new()
            {
                ["entries"] = Prop("boolean", "Include the stored entries (default false)."),
                ["reload"] = Prop("boolean", "Re-read and merge all shards from disk before reporting (default false)."),
                ["limit"] = Prop("integer", "Maximum entries to return, 1-2000 (default 100)."),
            }),
        Tool("startup_auto_apply_probe",
            "Test immediate background application through the real Startup selection commands on a detached view model. "
                + "Checks per-row progress, concurrent rows, failure and retry. Does not change Windows or the decision ledger.", new()),
        Tool("startup_service_probe",
            "Deny then allow one real service through the startup toggle and verify the start type, "
                + "stop on deny, start on allow, and exact restoration of the original start type, "
                + "delayed-start flag and running state. Also checks that a service with running "
                + "dependents is reported rather than stopped. Writes nothing to the decision ledger. "
                + "Briefly stops a real service; debug surface only.",
            new() { ["name"] = Prop("string", "Service name (default W32Time). Pick one that is safe to stop briefly.") }),
        Tool("startup_ledger_probe",
            "Run isolated regression checks against synthetic data, a temporary folder and a scratch "
                + "class id: cross-machine merge, per-machine shards & HLC & watcher & storage sync, "
                + "reset epoch, sync conflict copies, unreadable files, identity keys and the browser "
                + "add-on switch. Reads no real startup entry and never touches the real decision files.",
            new() { ["scenario"] = Prop("string", "Scenario: merge | shards | epoch | conflict | poison | identity | addon | all (default all).") }),
        Tool("disk_space_operation_queue_probe",
            "Verify the disk operation queue with isolated fixtures.",
            new() { ["scenario"] = Prop("string", "queue (default) | pause | progress | scroll_state (read visible disk list position and status) | scroll_restore (verify progress, pause and large_size at top, non-top, middle, bottom, last group and padded positions, plus row refresh and status restoration) | operation_scroll (click real Clean/Move/Restore/batch buttons through confirm & DirectoryLockWindow dialogs across top/middle/bottom/deep/padded positions, queued/rapid re-clicks, and progress bursts, verifying focus/scroll stability) | exit_guard") }),
        Tool("list_virtualization_probe",
            "Measure virtualized optimization, antivirus, personalization, disk and tool lists with synthetic rows. Checks navigation, filtering, recycling and layout in an isolated window.",
            new()),
        Tool("startup_virtualization_probe",
            "Toggle showing Windows system components on/off on the live Startup tab, verify UI virtualization "
                + "(realized containers stay small vs hundreds of rows), measure toggle latency, and check "
                + "group collapse/expand plus virtualized nav click and scroll sync. Restores all user settings afterwards.",
            new()),
        Tool("disk_space_move_checked",
            "Run the batch move (each checked relocation item to its own selected drive) without the GUI confirmation. Destructive; debug surface only.",
            new()
            {
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = Prop("string", "Relocation item NameKey."),
                    ["description"] = "If given, sets the checked state to exactly these items first; otherwise uses the current checkboxes.",
                },
                ["timeout_seconds"] = Prop("integer", "Max seconds to wait (default 1800)."),
            }),
        Tool("user_folder_redirect_probe",
            "Redirect a throwaway per-user known folder (registered under a random id, removed afterwards; the user's own folders are never touched) "
                + "through the same code the user-folder move uses: the shell redirect, the manual copy fallback after a shell failure, a locked file "
                + "(both paths fail, source and path stay intact, error carries the HRESULT and file name), and cancellation.",
            new()
            {
                ["scenario"] = Prop("string", "all | shell | fallback | locked | cancel (default all)."),
                ["target_root"] = Prop("string", "NTFS folder to create the targets in, e.g. D:\\Temp (default: the temp folder)."),
            }),
        Tool("storage_move_probe",
            "Exercise configuration move conflict dialogs, cancellation, and file preservation in temporary folders.", new()),
        Tool("auto_update_probe",
            "Check startup and periodic update schedules, nested Runtime layout, per-install single-instance enforcement (including IPC window activation and real duplicate launch), and SelfUpdateApplier (payload replacement and preservation of Config, Logs, and Tools\\Activator).",
            new()));

    private static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required is { Length: > 0 })
            schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };
}
