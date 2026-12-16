using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Mcp;

internal static class NtfsOptimizationProbe
{
    private const string FileSystemSubKeyPath = @"SYSTEM\CurrentControlSet\Control\FileSystem";
    private const string SyntheticProbeKeyPrefix = @"Software\JeekWindowsOptimizer\DebugProbe\Ntfs";

    private static readonly string[] ExpectedNameKeys =
    [
        "DisableNtfsLastAccessUpdateName",
        "DisableNtfs8Dot3NameCreationName",
        "EnableNtfsTrimName",
        "IncreaseNtfsMemoryUsageName",
    ];

    public static async Task<string> DescribeStatusAsync(MainViewModel vm)
    {
        var sb = new StringBuilder();
        var items = FindNtfsItems(vm);

        sb.AppendLine($"registeredNtfsItems={items.Count}/{ExpectedNameKeys.Length}");
        foreach (var (category, item) in items)
        {
            sb.AppendLine(
                $"[{category}] {item.GroupNameKey}/{item.NameKey}: "
                    + $"optimized={item.IsOptimized} checked={item.IsChecked} "
                    + $"shouldReboot={item.ShouldReboot} name=\"{item.Name}\""
            );
        }

        var (regSnapshot, fsutilOutput) = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => (ReadRegistrySnapshot(), QueryFsutilBehavior())
        );

        sb.AppendLine();
        sb.AppendLine("registry:");
        foreach (var (name, value) in regSnapshot)
            sb.AppendLine($"  {name}={(value is null ? "(missing)" : $"{value} (0x{value:X8})")}");

        sb.AppendLine();
        sb.AppendLine("fsutil:");
        foreach (var line in fsutilOutput)
            sb.AppendLine($"  {line}");

        return sb.ToString();
    }

    public static async Task<string> RunProbeAsync(MainViewModel vm, bool includeLiveToggle)
    {
        var sb = new StringBuilder();
        var failures = new List<string>();

        void Check(bool condition, string message)
        {
            if (condition)
                sb.AppendLine($"[PASS] {message}");
            else
            {
                failures.Add(message);
                sb.AppendLine($"[FAIL] {message}");
            }
        }

        var items = FindNtfsItems(vm);
        Check(items.Count == ExpectedNameKeys.Length, $"all 4 NTFS items registered ({items.Count}/{ExpectedNameKeys.Length})");
        foreach (var key in ExpectedNameKeys)
        {
            var match = items.FirstOrDefault(x => x.Item.NameKey == key);
            Check(
                match.Item is not null && match.Item.GroupNameKey == "Storage",
                $"item {key} registered under Storage group"
            );
        }

        // Isolated HKCU regression tests.
        await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var probeSubKey = $@"{SyntheticProbeKeyPrefix}\{Guid.NewGuid():N}";
                try
                {
                    // 1. DisableNtfsLastAccessUpdateItem bitfield checks (DisableLastAccess = 1).
                    Check(!DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess missing key => false");

                    using (var key = Registry.CurrentUser.CreateSubKey(probeSubKey, writable: true))
                    {
                        key!.SetValue(DisableNtfsLastAccessUpdateItem.ValueName, unchecked((int)0x80000001), RegistryValueKind.DWord);
                    }
                    Check(DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess 0x80000001 (DisableLastAccess=1) => true");

                    using (var key = Registry.CurrentUser.CreateSubKey(probeSubKey, writable: true))
                    {
                        key!.SetValue(DisableNtfsLastAccessUpdateItem.ValueName, 1, RegistryValueKind.DWord);
                    }
                    Check(DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess 0x00000001 => true");

                    using (var key = Registry.CurrentUser.CreateSubKey(probeSubKey, writable: true))
                    {
                        key!.SetValue(DisableNtfsLastAccessUpdateItem.ValueName, unchecked((int)0x80000003), RegistryValueKind.DWord);
                    }
                    Check(!DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess 0x80000003 (System Managed) => false (not DisableLastAccess=1)");

                    DisableNtfsLastAccessUpdateItem.ApplyRegistryState(Registry.CurrentUser, probeSubKey, true);
                    Check(DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess ApplyRegistryState(true) => 0x80000001");

                    DisableNtfsLastAccessUpdateItem.ApplyRegistryState(Registry.CurrentUser, probeSubKey, false);
                    Check(!DisableNtfsLastAccessUpdateItem.IsLastAccessDisabled(Registry.CurrentUser, probeSubKey), "lastAccess ApplyRegistryState(false) => 0x80000002");

                    // 2. EnableNtfsTrimItem missing/legacy/modern checks.
                    var trimSubKey = $@"{probeSubKey}\Trim";
                    Check(EnableNtfsTrimItem.IsTrimEnabled(Registry.CurrentUser, trimSubKey), "TRIM missing key => true (Windows default)");

                    using (var key = Registry.CurrentUser.CreateSubKey(trimSubKey, writable: true))
                    {
                        key!.SetValue(EnableNtfsTrimItem.LegacyDisableDeleteNotifyValueName, 1, RegistryValueKind.DWord);
                    }
                    Check(!EnableNtfsTrimItem.IsTrimEnabled(Registry.CurrentUser, trimSubKey), "TRIM legacy DisableDeleteNotify=1 => false");

                    EnableNtfsTrimItem.ApplyRegistryState(Registry.CurrentUser, trimSubKey, true);
                    Check(EnableNtfsTrimItem.IsTrimEnabled(Registry.CurrentUser, trimSubKey), "TRIM ApplyRegistryState(true) clears legacy override => true");

                    EnableNtfsTrimItem.ApplyRegistryState(Registry.CurrentUser, trimSubKey, false);
                    Check(!EnableNtfsTrimItem.IsTrimEnabled(Registry.CurrentUser, trimSubKey), "TRIM ApplyRegistryState(false) sets DisableDeleteNotification=1 => false");
                }
                finally
                {
                    Registry.CurrentUser.DeleteSubKeyTree(probeSubKey, throwOnMissingSubKey: false);
                }
            }
        );

        if (includeLiveToggle)
        {
            var originalReg = await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                ReadRegistrySnapshot
            );

            var prevBatching = OptimizationItem.InBatching;
            OptimizationItem.InBatching = true;
            try
            {
                foreach (var (_, item) in items)
                {
                    var initial = item.IsOptimized;
                    var toggledOk = await item.SetIsOptimized(!initial);
                    Check(toggledOk && item.IsOptimized == !initial, $"live toggle {item.NameKey}: {initial} -> {!initial}");

                    var revertedOk = await item.SetIsOptimized(initial);
                    Check(revertedOk && item.IsOptimized == initial, $"live revert {item.NameKey}: {!initial} -> {initial}");
                }
            }
            finally
            {
                OptimizationItem.InBatching = prevBatching;
                await OptimizationExecutionScheduler.RunAsync(
                    OptimizationExecutionAffinity.Background,
                    () => RestoreRegistrySnapshot(originalReg)
                );

                foreach (var (_, item) in items)
                    await item.Initialize();
            }

            var afterReg = await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                ReadRegistrySnapshot
            );
            var restoredExactly = originalReg.Count == afterReg.Count
                && originalReg.All(kv => afterReg.TryGetValue(kv.Key, out var v) && v == kv.Value);
            Check(restoredExactly, "live toggle restored exact original registry values");
        }

        sb.AppendLine();
        sb.AppendLine(failures.Count == 0 ? "RESULT: PASS" : $"RESULT: FAIL ({failures.Count} failures)");
        return sb.ToString();
    }

    private static List<(string Category, OptimizationItem Item)> FindNtfsItems(MainViewModel vm)
    {
        var expected = new HashSet<string>(ExpectedNameKeys, StringComparer.Ordinal);
        var result = new List<(string Category, OptimizationItem Item)>();
        var categories = new (string Name, List<OptimizationGroup> Groups)[]
        {
            ("Optimizing", vm.OptimizingGroups),
            ("Antivirus", vm.AntivirusGroups),
            ("Personal", vm.PersonalGroups),
        };

        foreach (var (name, groups) in categories)
        {
            foreach (var group in groups)
            {
                foreach (var item in group.Items)
                {
                    if (expected.Contains(item.NameKey))
                        result.Add((name, item));
                }
            }
        }

        return result;
    }

    private static Dictionary<string, int?> ReadRegistrySnapshot()
    {
        var names = new[]
        {
            "NtfsDisableLastAccessUpdate",
            "NtfsDisable8dot3NameCreation",
            "DisableDeleteNotification",
            "DisableDeleteNotify",
            "NtfsMemoryUsage",
        };
        var dict = new Dictionary<string, int?>(StringComparer.Ordinal);
        using var key = Registry.LocalMachine.OpenSubKey(FileSystemSubKeyPath, writable: false);
        foreach (var name in names)
            dict[name] = key?.GetValue(name) is int val ? val : null;
        return dict;
    }

    private static void RestoreRegistrySnapshot(Dictionary<string, int?> snapshot)
    {
        using var key = Registry.LocalMachine.CreateSubKey(FileSystemSubKeyPath, writable: true);
        if (key is null)
            return;

        foreach (var (name, value) in snapshot)
        {
            if (value is int intVal)
                key.SetValue(name, intVal, RegistryValueKind.DWord);
            else
                key.DeleteValue(name, throwOnMissingValue: false);
        }
    }

    private static List<string> QueryFsutilBehavior()
    {
        var queries = new[] { "DisableLastAccess", "Disable8dot3", "DisableDeleteNotify", "MemoryUsage" };
        var lines = new List<string>();
        var fsutilPath = Path.Combine(Environment.SystemDirectory, "fsutil.exe");

        foreach (var q in queries)
        {
            try
            {
                using var proc = Process.Start(
                    new ProcessStartInfo(fsutilPath, $"behavior query {q}")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    }
                );
                if (proc is null)
                    continue;

                var stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(5_000);
                foreach (var raw in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = raw.Trim();
                    if (trimmed.Length > 0)
                        lines.Add(trimmed);
                }
            }
            catch (Exception ex)
            {
                lines.Add($"{q}: error {ex.Message}");
            }
        }

        return lines;
    }
}
