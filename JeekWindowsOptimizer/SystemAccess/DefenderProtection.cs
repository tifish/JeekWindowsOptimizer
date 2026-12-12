using System.Diagnostics;
using System.Text.Json;
using DotNetRun;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public readonly record struct DefenderTamperProtectionStatus(
    bool? RuntimeIsEnabled,
    int RegistryValue,
    bool? RealTimeProtectionEnabled = null,
    string? AmRunningMode = null,
    bool HasThirdPartyAntivirus = false
)
{
    public bool IsOff =>
        RuntimeIsEnabled.HasValue
            ? !RuntimeIsEnabled.Value
            : RegistryValue is 0 or 4;

    public bool IsDefenderInactiveMode =>
        !string.IsNullOrWhiteSpace(AmRunningMode)
        && (
            AmRunningMode.Contains("Passive", StringComparison.OrdinalIgnoreCase)
            || AmRunningMode.Equals("Not running", StringComparison.OrdinalIgnoreCase)
        );

    public bool IsBlockingDefenderPolicies =>
        !IsOff
        && !IsDefenderInactiveMode
        && !(RuntimeIsEnabled is null && HasThirdPartyAntivirus);

    public string DetectionSource =>
        RuntimeIsEnabled.HasValue ? "WmiMpComputerStatus" : "RegistryFallback";
}

public static class DefenderProtection
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(DefenderProtection));

    public const string TamperProtectionSettingsUri = "windowsdefender://threatsettings";
    public const string FallbackDefenderSettingsUri = "ms-settings:windowsdefender";

    private static readonly RegistryValue TamperProtectionRegistryValue = new(
        @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows Defender\Features",
        "TamperProtection"
    );

    private static readonly Lock CacheLock = new();
    private const long StatusCacheTtlMs = 2_500;
    private static Task<DefenderTamperProtectionStatus>? _inFlightQuery;
    private static DefenderTamperProtectionStatus? _cachedStatus;
    private static long _cachedAtTick;

    internal static Func<Task<DefenderTamperProtectionStatus>>? StatusOverrideForTesting { get; set; }
    internal static Action? OpenSettingsOverrideForTesting { get; set; }

    public static Task<DefenderTamperProtectionStatus> GetTamperProtectionStatus(bool forceRefresh = false)
    {
        if (StatusOverrideForTesting is { } statusOverride)
            return statusOverride();

        lock (CacheLock)
        {
            var now = Environment.TickCount64;
            if (!forceRefresh && _cachedStatus is { } cached && now - _cachedAtTick < StatusCacheTtlMs)
                return Task.FromResult(cached);

            if (!forceRefresh && _inFlightQuery is { IsCompleted: false } inFlight)
                return inFlight;

            var query = QueryAndCacheLiveStatusAsync();
            _inFlightQuery = query;
            return query;
        }
    }

    private static async Task<DefenderTamperProtectionStatus> QueryAndCacheLiveStatusAsync()
    {
        var status = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            ReadLiveTamperProtectionStatus
        );
        lock (CacheLock)
        {
            _cachedStatus = status;
            _cachedAtTick = Environment.TickCount64;
        }
        return status;
    }

    public static void OpenTamperProtectionSettings()
    {
        if (OpenSettingsOverrideForTesting is { } openOverride)
        {
            openOverride();
            return;
        }

        try
        {
            using var _ = Process.Start(
                new ProcessStartInfo(TamperProtectionSettingsUri) { UseShellExecute = true }
            );
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(
                ex,
                $"Failed to open '{TamperProtectionSettingsUri}'; falling back to '{FallbackDefenderSettingsUri}'"
            );
            try
            {
                using var _ = Process.Start(
                    new ProcessStartInfo(FallbackDefenderSettingsUri) { UseShellExecute = true }
                );
            }
            catch (Exception fallbackEx)
            {
                Log.ZLogWarning(fallbackEx, $"Failed to open '{FallbackDefenderSettingsUri}'");
            }
        }
    }

    private static DefenderTamperProtectionStatus ReadLiveTamperProtectionStatus()
    {
        var (runtimeIsEnabled, realTimeEnabled, runningMode) = TryReadWmiMpComputerStatus();
        var registryValue = TamperProtectionRegistryValue.GetValue(0);

        var hasThirdPartyAv =
            runtimeIsEnabled is null
            && registryValue is not (0 or 4)
            && AntiVirus.HasThirdPartyAntivirusInstalled();

        return new DefenderTamperProtectionStatus(
            runtimeIsEnabled,
            registryValue,
            realTimeEnabled,
            runningMode,
            hasThirdPartyAv
        );
    }

    private static (bool? IsTamperProtected, bool? RealTimeProtectionEnabled, string? AmRunningMode)
        TryReadWmiMpComputerStatus()
    {
        try
        {
            var result = PowerShellRunner.Run(
                "$s = Get-CimInstance -Namespace 'root\\Microsoft\\Windows\\Defender' -ClassName MSFT_MpComputerStatus -ErrorAction Stop | Select-Object -First 1; "
                + "if ($null -ne $s) { [pscustomobject]@{ IsTamperProtected = $s.IsTamperProtected; RealTimeProtectionEnabled = $s.RealTimeProtectionEnabled; AMRunningMode = $s.AMRunningMode } | ConvertTo-Json -Compress }",
                timeoutMs: 15_000);

            if (result.Succeeded && !string.IsNullOrWhiteSpace(result.StdOut))
            {
                using var doc = JsonDocument.Parse(result.StdOut.Trim());
                var root = doc.RootElement;
                var isTamperProtected = TryReadBool(root, "IsTamperProtected");
                var realTimeEnabled = TryReadBool(root, "RealTimeProtectionEnabled");
                var runningMode = TryReadString(root, "AMRunningMode");
                if (isTamperProtected.HasValue || realTimeEnabled.HasValue || runningMode is not null)
                    return (isTamperProtected, realTimeEnabled, runningMode);
            }

            Log.ZLogWarning($"MSFT_MpComputerStatus returned no rows; using the registry fallback");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to query MSFT_MpComputerStatus via CIM; using the registry fallback");
        }

        return (null, null, null);
    }

    private static bool? TryReadBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(el.GetString(), out var b) => b,
            _ => null,
        };
    }

    private static string? TryReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
