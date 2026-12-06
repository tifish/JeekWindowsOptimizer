using System.Text.Json;

namespace JeekWindowsOptimizer;

/// <summary>
///     Paging file configuration through PowerShell CIM/WMI (AOT-safe, no System.Management).
/// </summary>
public static class PagingFile
{
    public readonly record struct Setting(string Path, uint InitialSizeMb, uint MaximumSizeMb)
    {
        public bool IsSystemManaged => InitialSizeMb == 0 && MaximumSizeMb == 0;
    }

    public readonly record struct Usage(string Path, long AllocatedBytes, long CurrentUsageBytes);

    public readonly record struct State(
        bool AutomaticallyManaged,
        IReadOnlyList<Setting> Settings,
        IReadOnlyList<Usage> Usages
    );

    public static State GetState()
    {
        try
        {
            const string script =
                "$cs = Get-CimInstance -ClassName Win32_ComputerSystem -Property AutomaticManagedPagefile | Select-Object -First 1; "
                + "$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting | ForEach-Object { [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize } }); "
                + "$usages = @(Get-CimInstance -ClassName Win32_PageFileUsage | ForEach-Object { [pscustomobject]@{ Name = [string]$_.Name; AllocatedBaseSize = [int64]$_.AllocatedBaseSize; CurrentUsage = [int64]$_.CurrentUsage } }); "
                + "[pscustomobject]@{ Auto = [bool]($cs.AutomaticManagedPagefile); Settings = $settings; Usages = $usages } | ConvertTo-Json -Depth 4 -Compress";

            var result = PowerShellRunner.Run(script, timeoutMs: 20_000);
            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StdOut))
            {
                using var doc = JsonDocument.Parse(result.StdOut.Trim());
                var root = doc.RootElement;
                var auto = root.TryGetProperty("Auto", out var autoEl) && autoEl.ValueKind == JsonValueKind.True;

                var settings = new List<Setting>();
                if (root.TryGetProperty("Settings", out var sEl))
                {
                    foreach (var item in EnumerateElements(sEl))
                    {
                        settings.Add(new Setting(
                            ReadString(item, "Name"),
                            ReadUInt32(item, "InitialSize"),
                            ReadUInt32(item, "MaximumSize")
                        ));
                    }
                }

                var usages = new List<Usage>();
                if (root.TryGetProperty("Usages", out var uEl))
                {
                    foreach (var item in EnumerateElements(uEl))
                    {
                        usages.Add(new Usage(
                            ReadString(item, "Name"),
                            ReadInt64(item, "AllocatedBaseSize") * 1024 * 1024,
                            ReadInt64(item, "CurrentUsage") * 1024 * 1024
                        ));
                    }
                }

                return new State(auto, settings, usages);
            }
        }
        catch
        {
            // Fall back to default state.
        }

        return new State(true, [], []);
    }

    public static bool IsAutomaticallyManaged() => GetState().AutomaticallyManaged;

    public static IReadOnlyList<Setting> GetSettings() => GetState().Settings;

    public static IReadOnlyList<Usage> GetUsage() => GetState().Usages;

    public static void RestoreAutomatic()
    {
        const string script =
            "$ErrorActionPreference = 'Stop'; "
            + "Get-WmiObject -Class Win32_PageFileSetting | ForEach-Object { $_.Delete() }; "
            + "$cs = Get-WmiObject -Class Win32_ComputerSystem; "
            + "if (-not $cs.AutomaticManagedPagefile) { $cs.AutomaticManagedPagefile = $true; $cs.Put() | Out-Null }";

        var result = PowerShellRunner.Run(script, timeoutMs: 30_000);
        if (!result.Succeeded)
            throw new IOException($"Failed to restore automatic paging file: {result.StdErr.Trim()}");
    }

    public static void MoveTo(string driveRoot)
    {
        var target = Path.Join(Path.GetPathRoot(driveRoot) ?? driveRoot, "pagefile.sys");
        var quoted = PowerShellRunner.QuoteSingle(target);

        var script =
            "$ErrorActionPreference = 'Stop'; "
            + $"$target = {quoted}; "
            + "$cs = Get-WmiObject -Class Win32_ComputerSystem; "
            + "$wasAuto = [bool]$cs.AutomaticManagedPagefile; "
            + "if ($wasAuto) { $cs.AutomaticManagedPagefile = $false; $cs.Put() | Out-Null }; "
            + "try { "
            + "  $existing = Get-WmiObject -Class Win32_PageFileSetting | Where-Object { $_.Name -ieq $target } | Select-Object -First 1; "
            + "  if ($null -ne $existing) { $existing.InitialSize = 0; $existing.MaximumSize = 0; $existing.Put() | Out-Null } "
            + "  else { Set-WmiInstance -Class Win32_PageFileSetting -Arguments @{ Name = $target; InitialSize = 0; MaximumSize = 0 } | Out-Null }; "
            + "  Get-WmiObject -Class Win32_PageFileSetting | Where-Object { $_.Name -ine $target } | ForEach-Object { $_.Delete() }; "
            + "} catch { "
            + "  if ($wasAuto) { $cs2 = Get-WmiObject -Class Win32_ComputerSystem; $cs2.AutomaticManagedPagefile = $true; $cs2.Put() | Out-Null }; "
            + "  throw "
            + "}";

        var result = PowerShellRunner.Run(script, timeoutMs: 30_000);
        if (!result.Succeeded)
            throw new IOException($"Failed to move paging file to {target}: {result.StdErr.Trim()}");
    }

    private static IEnumerable<JsonElement> EnumerateElements(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    yield return item;
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            yield return el;
        }
    }

    private static string ReadString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? ""
            : "";

    private static uint ReadUInt32(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetUInt32(out var v)
            ? v
            : 0u;

    private static long ReadInt64(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var v)
            ? v
            : 0L;
}
