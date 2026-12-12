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

    public static async Task<State> GetStateAsync(CancellationToken cancellationToken = default)
    {
        const string script =
            "$ErrorActionPreference = 'Stop'; "
            + "$cs = Get-CimInstance -ClassName Win32_ComputerSystem -Property AutomaticManagedPagefile | Select-Object -First 1; "
            + "$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting | ForEach-Object { [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize } }); "
            + "$usages = @(Get-CimInstance -ClassName Win32_PageFileUsage | ForEach-Object { [pscustomobject]@{ Name = [string]$_.Name; AllocatedBaseSize = [int64]$_.AllocatedBaseSize; CurrentUsage = [int64]$_.CurrentUsage } }); "
            + "[pscustomobject]@{ Auto = [bool]($cs.AutomaticManagedPagefile); Settings = $settings; Usages = $usages } | ConvertTo-Json -Depth 4 -Compress";

        var result = await PowerShellRunner.RunAsync(script, timeoutMs: 20_000, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StdOut))
            throw new IOException($"Failed to read paging file state: {result.StdErr.Trim()}");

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

    public static async Task RestoreAutomaticAsync(CancellationToken cancellationToken = default)
    {
        const string script =
            "$ErrorActionPreference = 'Stop'; "
            + "Get-CimInstance -ClassName Win32_PageFileSetting | Remove-CimInstance; "
            + "$cs = Get-CimInstance -ClassName Win32_ComputerSystem | Select-Object -First 1; "
            + "if (-not $cs.AutomaticManagedPagefile) { Set-CimInstance -InputObject $cs -Property @{ AutomaticManagedPagefile = $true } }";

        var result = await PowerShellRunner.RunAsync(script, timeoutMs: 30_000, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw new IOException($"Failed to restore automatic paging file: {result.StdErr.Trim()}");
    }

    public static async Task MoveToAsync(string driveRoot, CancellationToken cancellationToken = default)
    {
        var target = Path.Join(Path.GetPathRoot(driveRoot) ?? driveRoot, "pagefile.sys");
        var quoted = PowerShellRunner.QuoteSingle(target);

        var script =
            "$ErrorActionPreference = 'Stop'; "
            + $"$target = {quoted}; "
            + "$cs = Get-CimInstance -ClassName Win32_ComputerSystem | Select-Object -First 1; "
            + "$wasAuto = [bool]$cs.AutomaticManagedPagefile; "
            + "if ($wasAuto) { Set-CimInstance -InputObject $cs -Property @{ AutomaticManagedPagefile = $false } }; "
            + "try { "
            + "  $existing = Get-CimInstance -ClassName Win32_PageFileSetting | Where-Object { $_.Name -ieq $target } | Select-Object -First 1; "
            + "  if ($null -ne $existing) { Set-CimInstance -InputObject $existing -Property @{ InitialSize = [uint32]0; MaximumSize = [uint32]0 } } "
            + "  else { New-CimInstance -ClassName Win32_PageFileSetting -Property @{ Name = $target; InitialSize = [uint32]0; MaximumSize = [uint32]0 } | Out-Null }; "
            + "  Get-CimInstance -ClassName Win32_PageFileSetting | Where-Object { $_.Name -ine $target } | Remove-CimInstance; "
            + "} catch { "
            + "  if ($wasAuto) { $cs2 = Get-CimInstance -ClassName Win32_ComputerSystem | Select-Object -First 1; Set-CimInstance -InputObject $cs2 -Property @{ AutomaticManagedPagefile = $true } }; "
            + "  throw "
            + "}";

        var result = await PowerShellRunner.RunAsync(script, timeoutMs: 30_000, cancellationToken).ConfigureAwait(false);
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
