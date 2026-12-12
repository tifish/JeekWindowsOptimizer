using System.Globalization;
using System.Text.Json;

namespace JeekWindowsOptimizer;

internal sealed class ShadowCopyStorage
{
    internal record Snapshot(string Id, DateTime Created);

    internal static List<Snapshot> KeepNewest(IEnumerable<Snapshot> snapshots) =>
        snapshots.OrderByDescending(s => s.Created).ThenBy(s => s.Id, StringComparer.Ordinal).Skip(1).ToList();

    internal static List<Snapshot> List(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var letter = DiskSpaceItemManager.SystemDriveLetter + ":";
        var script =
            "$ErrorActionPreference = 'Stop'; "
            + $"$vol = (Get-CimInstance -ClassName Win32_Volume -Filter \"DriveLetter='{letter}'\" | Select-Object -First 1).DeviceID; "
            + "$items = @(Get-CimInstance -ClassName Win32_ShadowCopy | Where-Object { $_.VolumeName -ieq $vol -and $_.ClientAccessible -eq $true } | "
            + "ForEach-Object { [pscustomobject]@{ Id = [string]$_.ID; Created = ([datetime]$_.InstallDate).ToString('O') } }); "
            + "$items | ConvertTo-Json -Compress";

        var result = PowerShellRunner.RunAsync(script, timeoutMs: 30_000, cancellationToken: token).GetAwaiter().GetResult();
        if (!result.Succeeded)
            throw new IOException("Failed to list shadow copies: " + result.StdErr.Trim());

        var text = result.StdOut.Trim();
        if (string.IsNullOrEmpty(text) || text == "null")
            return [];

        var list = new List<Snapshot>();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in doc.RootElement.EnumerateArray())
                TryAddSnapshot(el, list);
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            TryAddSnapshot(doc.RootElement, list);
        }
        return list;
    }

    private static void TryAddSnapshot(JsonElement el, List<Snapshot> list)
    {
        if (el.TryGetProperty("Id", out var idEl)
            && el.TryGetProperty("Created", out var crEl)
            && Guid.TryParse(idEl.GetString(), out var id)
            && DateTime.TryParse(crEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var created))
        {
            list.Add(new Snapshot(id.ToString("B"), created));
        }
    }

    internal static long UsedBytes(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var letter = DiskSpaceItemManager.SystemDriveLetter + ":";
        var script =
            "$ErrorActionPreference = 'Stop'; "
            + $"$vol = (Get-CimInstance -ClassName Win32_Volume -Filter \"DriveLetter='{letter}'\" | Select-Object -First 1).DeviceID; "
            + "[int64]$total = 0; "
            + "Get-CimInstance -ClassName Win32_ShadowStorage | ForEach-Object { "
            + "  if ($_.Volume.DeviceID -ieq $vol -and $_.DiffVolume.DeviceID -ieq $vol) { $total += [int64]$_.UsedSpace } "
            + "}; "
            + "$total";

        var result = PowerShellRunner.RunAsync(script, timeoutMs: 30_000, cancellationToken: token).GetAwaiter().GetResult();
        if (!result.Succeeded)
            throw new IOException("Failed to query shadow copy storage: " + result.StdErr.Trim());

        return long.TryParse(result.StdOut.Trim(), out var bytes) ? bytes : 0L;
    }
}
