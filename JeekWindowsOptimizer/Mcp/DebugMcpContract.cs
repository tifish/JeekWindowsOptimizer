using System.Text.Json.Nodes;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// The debug surface's tool contract. Every tool the host serves must appear
/// here — a tool missing from this list is invisible to clients.
/// </summary>
public static class DebugMcpContract
{
    public const string PathHelp =
        "Paths start from a root: App (the Application), Desktop (the desktop lifetime), "
        + "MainWindow, or MainVm (MainWindow.DataContext). Segments: '.Member' reads a property or field "
        + "(non-public included), '[0]' indexes a list, '[\"key\"]' indexes a dictionary, and "
        + "'#Name' finds a named control in the visual tree below the current object. "
        + "Examples: MainVm.Groups[0].Items[0].IsOptimized, MainWindow.#SearchTextBox.Text";

    public static JsonArray BuildToolList() => new(
        Tool("describe",
            "Overview of the running app: instance, windows, roots, path syntax, and log file. Start here.",
            new()),
        Tool("get_value", "Read a value from the app's object graph. " + PathHelp,
            new()
            {
                ["path"] = Prop("string", "Object path to read."),
                ["depth"] = Prop("integer", "Nested expansion depth, 0-5 (default 1)."),
            }, ["path"]),
        Tool("set_value", "Write a property, field, or list element on the UI thread. " + PathHelp,
            new()
            {
                ["path"] = Prop("string", "Object path to write."),
                ["value"] = new JsonObject
                {
                    ["description"] = "New JSON value; {$path: ...} passes a live object.",
                },
            }, ["path", "value"]),
        Tool("invoke", "Execute an ICommand or call a method on the UI thread. " + PathHelp,
            new()
            {
                ["path"] = Prop("string", "Object path ending with a command or method."),
                ["args"] = new JsonObject { ["type"] = "array", ["description"] = "JSON arguments." },
                ["depth"] = Prop("integer", "Return expansion depth, 0-5 (default 1)."),
            }, ["path"]),
        Tool("list_members", "List properties, fields, and methods at a path. " + PathHelp,
            new() { ["path"] = Prop("string", "Object path to inspect.") }, ["path"]),
        Tool("visual_tree", "Dump the visual tree below a visual.",
            new()
            {
                ["path"] = Prop("string", "Starting Visual path (default MainWindow)."),
                ["max_depth"] = Prop("integer", "Maximum depth (default 12)."),
            }),
        Tool("screenshot", "Render the main window to PNG.", new()),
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
        Tool("tool_items",
            "List the Tools tab's groups and items (every loaded tool, including ones hidden by the search filter) with execution kind, availability and target. Optional tools whose files are missing are not loaded.",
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
        Tool("service_probe",
            "Report whether a Windows service exists and its start mode.",
            new() { ["name"] = Prop("string", "Service name.") }, ["name"]),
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
        Tool("group_navigation_probe", "Test actual routed navigation clicks and heading alignment, including repeat clicks, collapsed/filtered groups and a short final group. No cleanup or relocation is performed.", new()),
        Tool("ui_layout_probe", "Verify UI chrome stability (header/footer height invariant across all 6 tabs in Dark and Light themes), contextual optimization controls, and inline search behavior.", new()),
        Tool("disk_space_items",
            "List the Disk Space tab's items (cleanup and relocation) with global scanning/busy state, scan/clean/move command availability, size, large-size (>= 1 GB) highlight flag, per-item state, checked flag, current location, target drives, and object paths. Creates the items if the tab has not been shown yet.",
            new()),
        Tool("virtual_disk_migration_probe", "Test WSL orchestration and real Docker disk copy/junction/restore against isolated temporary fixtures. Does not move installed distributions or Docker data.", new()),
        Tool("wsl_native_migration_probe", "Create a random temporary WSL 2 distribution, migrate it across two NTFS drives and back, verify its exported filesystem, then unregister only that fixture. Does not move user distributions.", new()),
        Tool("disk_space_cleanup_probe",
            "Run isolated cleanup regression checks in the app. Does not clean user data.",
            new() { ["scenario"] = Prop("string", "Scenario: accuracy | browser | nuget | user_dumps | queue | pause | progress | exit_guard | shadows | hibernation | drivers | graphics | installer_baseline | lcu | developer | pnpm | selection | services | disk_cleanup | previous_installation | mft | large_size.") }),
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
                + "whether it runs at startup now, the remembered decision and where that decision was made. "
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
        Tool("startup_delete_probe",
            "Run isolated end-to-end deletion checks against temporary scratch fixtures (Run, RunOnce, Startup folder shortcut, "
                + "Scheduled Task, Service, Boot driver protection, Explorer/IE extensions, existing-file safety guard, and ViewModel). "
                + "Cleans up all scratch fixtures and never touches real user startup entries or the decision ledger.",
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
        Tool("storage_move_probe",
            "Exercise configuration move conflict dialogs, cancellation, and file preservation in temporary folders.", new()),
        Tool("auto_update_probe",
            "Check startup and periodic update schedules, per-install single-instance enforcement (including IPC window activation and real duplicate launch), and AutoUpdate.ps1 (install-dir process filtering, timeout/termination, file swap, preservation, and cleanup).",
            new()));

    private static JsonObject Tool(string name, string description, JsonObject properties, string[]? required = null)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required is { Length: > 0 })
            schema["required"] = new JsonArray([.. required.Select(JsonNode (r) => r)]);
        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    private static JsonObject Prop(string type, string description) =>
        new() { ["type"] = type, ["description"] = description };
}
