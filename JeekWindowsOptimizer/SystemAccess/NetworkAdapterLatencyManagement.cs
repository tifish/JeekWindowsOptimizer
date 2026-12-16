using System.Globalization;
using System.Runtime.InteropServices;
using JeekTools;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

public readonly record struct NetworkLatencyParamStatus(
    string Keyword,
    string CurrentValue,
    string TargetValue,
    string RevertValue,
    bool IsOptimized
);

public readonly record struct NetworkAdapterLatencyStatus(
    string SubKeyName,
    string DriverDesc,
    string? NetCfgInstanceId,
    int IfType,
    IReadOnlyList<NetworkLatencyParamStatus> Params,
    bool IsOptimized
);

/// <summary>
/// Dynamically probes and tunes low-latency NDIS advanced properties on physical network adapters
/// (RSS enabled, RSS max queues, Flow Control off, Interrupt Moderation off, TCP RSC off).
/// Skips virtual, VPN, loopback, hidden adapters, and any property a driver does not explicitly declare.
/// </summary>
public static partial class NetworkAdapterLatencyManagement
{
    private static readonly ILogger Log = LogManager.CreateLogger(
        nameof(NetworkAdapterLatencyManagement)
    );

    public const string DefaultNetworkAdapterClassPath =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    private const string NetworkClassGuidString = "{4d36e972-e325-11ce-bfc1-08002be10318}";
    private static readonly Guid NetworkClassGuid = new("4d36e972-e325-11ce-bfc1-08002be10318");

    private const int NcfVirtual = 0x1;
    private const int NcfPhysical = 0x4;
    private const int NcfHidden = 0x8;
    private const int IfTypeEthernetCsmacd = 6;
    private const int IfTypeIeee80211 = 71;

    private const uint DigcfPresent = 0x00000002;
    private const uint SpdrpDriver = 0x00000009;
    private const uint DifPropertyChange = 0x00000012;
    private const uint DicsPropChange = 0x00000003;
    private const uint DicsFlagConfigSpecific = 0x00000002;
    private const uint CrSuccess = 0;
    private const uint DnStarted = 0x00000008;
    private const uint DnHasProblem = 0x00000400;
    private const uint CmProbDisabled = 22;

    private enum LatencyParamMode
    {
        EnableOne,
        MaximizePositiveInt,
        DisableZero,
    }

    private readonly record struct LatencyParamRule(
        string Keyword,
        LatencyParamMode Mode,
        string FallbackRevert
    );

    private static readonly LatencyParamRule[] ParamRules =
    [
        new("*RSS", LatencyParamMode.EnableOne, "1"),
        new("*NumRssQueues", LatencyParamMode.MaximizePositiveInt, "2"),
        new("*FlowControl", LatencyParamMode.DisableZero, "3"),
        new("*InterruptModeration", LatencyParamMode.DisableZero, "1"),
        new("*RscIPv4", LatencyParamMode.DisableZero, "1"),
        new("*RscIPv6", LatencyParamMode.DisableZero, "1"),
    ];

    public static bool HasTunablePhysicalAdapters(
        RegistryHive hive = RegistryHive.LocalMachine,
        string classKeyPath = DefaultNetworkAdapterClassPath
    )
    {
        return GetTunablePhysicalAdapterStatuses(hive, classKeyPath).Count > 0;
    }

    public static bool AreAllOptimized(
        RegistryHive hive = RegistryHive.LocalMachine,
        string classKeyPath = DefaultNetworkAdapterClassPath
    )
    {
        var adapters = GetTunablePhysicalAdapterStatuses(hive, classKeyPath);
        return adapters.Count > 0 && adapters.All(adapter => adapter.IsOptimized);
    }

    public static IReadOnlyList<NetworkAdapterLatencyStatus> GetTunablePhysicalAdapterStatuses(
        RegistryHive hive = RegistryHive.LocalMachine,
        string classKeyPath = DefaultNetworkAdapterClassPath
    )
    {
        var results = new List<NetworkAdapterLatencyStatus>();
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var classKey = baseKey.OpenSubKey(classKeyPath, writable: false);
        if (classKey is null)
            return results;

        var subKeys = classKey.GetSubKeyNames();
        Array.Sort(subKeys, StringComparer.Ordinal);

        foreach (var subKeyName in subKeys)
        {
            if (!IsAdapterIndexName(subKeyName))
                continue;

            using var adapterKey = classKey.OpenSubKey(subKeyName, writable: false);
            if (adapterKey is null || !IsPhysicalNetworkAdapter(adapterKey, out var ifType))
                continue;

            var latencyParams = ReadLatencyParams(adapterKey);
            if (latencyParams.Count == 0)
                continue;

            // Skip adapters whose only supported params already equal driver defaults and are optimized.
            var hasTunableRange = latencyParams.Any(p =>
                !string.Equals(p.TargetValue, p.RevertValue, StringComparison.Ordinal)
                || !p.IsOptimized
            );
            if (!hasTunableRange)
                continue;

            var driverDesc = adapterKey.GetValue("DriverDesc")?.ToString() ?? subKeyName;
            var netCfgInstanceId = adapterKey.GetValue("NetCfgInstanceId")?.ToString();
            var isOptimized = latencyParams.All(p => p.IsOptimized);

            results.Add(
                new NetworkAdapterLatencyStatus(
                    subKeyName,
                    driverDesc,
                    netCfgInstanceId,
                    ifType,
                    latencyParams,
                    isOptimized
                )
            );
        }

        return results;
    }

    public static bool Apply(
        bool optimize,
        RegistryHive hive = RegistryHive.LocalMachine,
        string classKeyPath = DefaultNetworkAdapterClassPath,
        bool restartAdapters = true
    )
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var classKey = baseKey.OpenSubKey(classKeyPath, writable: false);
        if (classKey is null)
            return false;

        var touchedAny = false;
        var modifiedAdapters = new List<(string SubKeyName, string DriverDesc, string? NetCfgInstanceId)>();

        var subKeys = classKey.GetSubKeyNames();
        Array.Sort(subKeys, StringComparer.Ordinal);

        foreach (var subKeyName in subKeys)
        {
            if (!IsAdapterIndexName(subKeyName))
                continue;

            List<NetworkLatencyParamStatus> latencyParams;
            string driverDesc;
            string? netCfgInstanceId;
            using (var probeKey = classKey.OpenSubKey(subKeyName, writable: false))
            {
                if (probeKey is null || !IsPhysicalNetworkAdapter(probeKey, out _))
                    continue;

                latencyParams = ReadLatencyParams(probeKey);
                if (latencyParams.Count == 0)
                    continue;

                var hasTunableRange = latencyParams.Any(p =>
                    !string.Equals(p.TargetValue, p.RevertValue, StringComparison.Ordinal)
                    || !p.IsOptimized
                );
                if (!hasTunableRange)
                    continue;

                driverDesc = probeKey.GetValue("DriverDesc")?.ToString() ?? subKeyName;
                netCfgInstanceId = probeKey.GetValue("NetCfgInstanceId")?.ToString();
            }

            using var adapterKey = classKey.OpenSubKey(subKeyName, writable: true);
            if (adapterKey is null)
                continue;

            touchedAny = true;
            var adapterModified = false;

            foreach (var param in latencyParams)
            {
                var desired = optimize ? param.TargetValue : param.RevertValue;
                if (string.Equals(param.CurrentValue, desired, StringComparison.Ordinal))
                    continue;

                adapterKey.SetValue(param.Keyword, desired, RegistryValueKind.String);
                adapterModified = true;
            }

            if (adapterModified)
                modifiedAdapters.Add((subKeyName, driverDesc, netCfgInstanceId));
        }

        if (!touchedAny)
            return false;

        if (restartAdapters && hive == RegistryHive.LocalMachine && modifiedAdapters.Count > 0)
        {
            foreach (var (subKeyName, driverDesc, netCfgInstanceId) in modifiedAdapters)
            {
                if (!RestartAdapter(subKeyName, netCfgInstanceId, driverDesc))
                {
                    Log.ZLogWarning(
                        $"Failed to restart network adapter [{subKeyName}] {driverDesc}; registry changes are saved and will apply after adapter reset or reboot."
                    );
                }
            }
        }

        var afterStatuses = GetTunablePhysicalAdapterStatuses(hive, classKeyPath);
        if (afterStatuses.Count == 0)
            return false;

        return optimize
            ? afterStatuses.All(a => a.IsOptimized)
            : afterStatuses.All(a =>
                a.Params.All(p => string.Equals(p.CurrentValue, p.RevertValue, StringComparison.Ordinal))
            );
    }

    internal static bool RestartAdapter(
        string subKeyName,
        string? netCfgInstanceId,
        string driverDesc
    )
    {
        if (TryRestartViaSetupApi(subKeyName, out var handled))
            return handled;

        if (!string.IsNullOrWhiteSpace(netCfgInstanceId))
            return TryRestartViaPowerShell(netCfgInstanceId, driverDesc);

        return false;
    }

    private static unsafe bool TryRestartViaSetupApi(string subKeyName, out bool succeeded)
    {
        succeeded = false;
        var expectedDriver = $@"{NetworkClassGuidString}\{subKeyName}";

        var classGuid = NetworkClassGuid;
        var devInfoSet = SetupDiGetClassDevs(in classGuid, nint.Zero, nint.Zero, DigcfPresent);
        if (devInfoSet == nint.Zero || devInfoSet == (nint)(-1))
            return false;

        try
        {
            var devInfoData = new SpDevInfoData { CbSize = (uint)sizeof(SpDevInfoData) };
            for (uint index = 0; SetupDiEnumDeviceInfo(devInfoSet, index, ref devInfoData); index++)
            {
                var driverValue = ReadDeviceRegistryString(devInfoSet, in devInfoData, SpdrpDriver);
                if (!string.Equals(driverValue, expectedDriver, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Only reinitialize started devices; do not wake disabled or non-started adapters.
                if (
                    CM_Get_DevNode_Status(out var status, out var problem, devInfoData.DevInst, 0)
                    == CrSuccess
                )
                {
                    var isDisabled = (status & DnHasProblem) != 0 && problem == CmProbDisabled;
                    var isStarted = (status & DnStarted) != 0;
                    if (isDisabled || !isStarted)
                    {
                        succeeded = true;
                        return true;
                    }
                }

                var propChange = new SpPropChangeParams
                {
                    ClassInstallHeader = new SpClassInstallHeader
                    {
                        CbSize = (uint)sizeof(SpClassInstallHeader),
                        InstallFunction = DifPropertyChange,
                    },
                    StateChange = DicsPropChange,
                    Scope = DicsFlagConfigSpecific,
                    HwProfile = 0,
                };

                if (
                    !SetupDiSetClassInstallParams(
                        devInfoSet,
                        ref devInfoData,
                        &propChange,
                        (uint)sizeof(SpPropChangeParams)
                    )
                )
                {
                    Log.ZLogWarning(
                        $"SetupDiSetClassInstallParams failed for {expectedDriver} with Win32 error {Marshal.GetLastPInvokeError()}"
                    );
                    return false;
                }

                if (!SetupDiCallClassInstaller(DifPropertyChange, devInfoSet, ref devInfoData))
                {
                    Log.ZLogWarning(
                        $"SetupDiCallClassInstaller(DIF_PROPERTYCHANGE) failed for {expectedDriver} with Win32 error {Marshal.GetLastPInvokeError()}"
                    );
                    return false;
                }

                succeeded = true;
                return true;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfoSet);
        }

        // Adapter key exists in registry, but no present PnP device matched (e.g. unplugged USB NIC).
        succeeded = true;
        return true;
    }

    private static bool TryRestartViaPowerShell(string netCfgInstanceId, string driverDesc)
    {
        try
        {
            var quotedGuid = PowerShellRunner.QuoteSingle(netCfgInstanceId);
            var script =
                $"$a = Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | "
                + $"Where-Object {{ $_.InterfaceGuid -eq {quotedGuid} -and $_.Status -ne 'Disabled' }}; "
                + $"if ($a) {{ $a | Restart-NetAdapter -Confirm:$false -ErrorAction Stop }}";
            var result = PowerShellRunner.Run(script, timeoutMs: 20_000);
            if (!result.Succeeded)
            {
                Log.ZLogWarning(
                    $"Restart-NetAdapter fallback failed for {driverDesc} ({netCfgInstanceId}): {result.StdErr}"
                );
            }
            return result.Succeeded;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Restart-NetAdapter fallback threw for {driverDesc} ({netCfgInstanceId})");
            return false;
        }
    }

    private static unsafe string? ReadDeviceRegistryString(
        nint devInfoSet,
        in SpDevInfoData devInfoData,
        uint property
    )
    {
        SetupDiGetDeviceRegistryProperty(
            devInfoSet,
            in devInfoData,
            property,
            out _,
            null,
            0,
            out var requiredBytes
        );
        if (requiredBytes < 2 || requiredBytes > 4096)
            return null;

        var buffer = new byte[requiredBytes];
        fixed (byte* ptr = buffer)
        {
            if (
                !SetupDiGetDeviceRegistryProperty(
                    devInfoSet,
                    in devInfoData,
                    property,
                    out _,
                    ptr,
                    requiredBytes,
                    out _
                )
            )
            {
                return null;
            }

            var text = Marshal.PtrToStringUni((nint)ptr, (int)(requiredBytes / 2));
            return text.TrimEnd('\0');
        }
    }

    private static bool IsAdapterIndexName(string name)
    {
        return name.Length == 4
            && char.IsAsciiDigit(name[0])
            && char.IsAsciiDigit(name[1])
            && char.IsAsciiDigit(name[2])
            && char.IsAsciiDigit(name[3]);
    }

    private static bool IsPhysicalNetworkAdapter(RegistryKey adapterKey, out int ifType)
    {
        ifType = 0;

        var characteristics = ReadNullableInt(adapterKey.GetValue("Characteristics"));
        if (characteristics is not { } flags)
            return false;
        if ((flags & NcfPhysical) == 0)
            return false;
        if ((flags & (NcfVirtual | NcfHidden)) != 0)
            return false;

        var rawIfType = ReadNullableInt(adapterKey.GetValue("*IfType"));
        if (rawIfType is not (IfTypeEthernetCsmacd or IfTypeIeee80211))
            return false;

        ifType = rawIfType.Value;
        return true;
    }

    private static List<NetworkLatencyParamStatus> ReadLatencyParams(RegistryKey adapterKey)
    {
        var list = new List<NetworkLatencyParamStatus>();
        using var paramsKey = adapterKey.OpenSubKey(@"Ndi\params", writable: false);
        if (paramsKey is null)
            return list;

        var existingParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var subKeyName in paramsKey.GetSubKeyNames())
            existingParams[subKeyName] = subKeyName;

        foreach (var rule in ParamRules)
        {
            if (!existingParams.TryGetValue(rule.Keyword, out var actualParamName))
                continue;

            using var paramKey = paramsKey.OpenSubKey(actualParamName, writable: false);
            if (paramKey is null)
                continue;

            var status = EvaluateParam(adapterKey, actualParamName, paramKey, rule);
            if (status is { } resolved)
                list.Add(resolved);
        }

        return list;
    }

    private static NetworkLatencyParamStatus? EvaluateParam(
        RegistryKey adapterKey,
        string paramName,
        RegistryKey paramKey,
        LatencyParamRule rule
    )
    {
        var defaultValue = paramKey.GetValue("default")?.ToString()?.Trim();
        var currentValue = adapterKey.GetValue(paramName)?.ToString()?.Trim() ?? defaultValue ?? "";

        using var enumKey = paramKey.OpenSubKey("enum", writable: false);

        switch (rule.Mode)
        {
            case LatencyParamMode.DisableZero:
            {
                if (enumKey is null || enumKey.GetValue("0") is null)
                    return null;

                var revertValue = ResolveEnumRevertValue(enumKey, defaultValue, rule.FallbackRevert);
                if (revertValue is null)
                    return null;

                return new NetworkLatencyParamStatus(
                    paramName,
                    currentValue,
                    TargetValue: "0",
                    RevertValue: revertValue,
                    IsOptimized: string.Equals(currentValue, "0", StringComparison.Ordinal)
                );
            }

            case LatencyParamMode.EnableOne:
            {
                if (enumKey is null || enumKey.GetValue("1") is null)
                    return null;

                var revertValue =
                    !string.IsNullOrWhiteSpace(defaultValue) && enumKey.GetValue(defaultValue) is not null
                        ? defaultValue
                        : rule.FallbackRevert;

                return new NetworkLatencyParamStatus(
                    paramName,
                    currentValue,
                    TargetValue: "1",
                    RevertValue: revertValue,
                    IsOptimized: string.Equals(currentValue, "1", StringComparison.Ordinal)
                );
            }

            case LatencyParamMode.MaximizePositiveInt:
            {
                if (enumKey is not null)
                {
                    var numericOptions = new List<(int Value, string Key)>();
                    foreach (var optionKey in enumKey.GetValueNames())
                    {
                        if (
                            int.TryParse(
                                optionKey,
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture,
                                out var parsed
                            )
                            && parsed > 0
                        )
                        {
                            numericOptions.Add((parsed, optionKey));
                        }
                    }

                    if (numericOptions.Count == 0)
                        return null;

                    numericOptions.Sort((a, b) => a.Value.CompareTo(b.Value));
                    var maxOption = numericOptions[^1];

                    string revertValue;
                    if (
                        !string.IsNullOrWhiteSpace(defaultValue)
                        && enumKey.GetValue(defaultValue) is not null
                    )
                    {
                        revertValue = defaultValue;
                    }
                    else if (enumKey.GetValue(rule.FallbackRevert) is not null)
                    {
                        revertValue = rule.FallbackRevert;
                    }
                    else
                    {
                        revertValue = numericOptions[0].Key;
                    }

                    var isOptimized =
                        int.TryParse(
                            currentValue,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var currentInt
                        ) && currentInt == maxOption.Value;

                    return new NetworkLatencyParamStatus(
                        paramName,
                        currentValue,
                        TargetValue: maxOption.Key,
                        RevertValue: revertValue,
                        IsOptimized: isOptimized
                    );
                }

                // Some drivers expose *NumRssQueues as an integer range (min/max/step) without an enum subkey.
                var paramType = paramKey.GetValue("type")?.ToString()?.Trim();
                if (
                    !string.Equals(paramType, "int", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(paramType, "dword", StringComparison.OrdinalIgnoreCase)
                )
                {
                    return null;
                }

                var maxRaw = paramKey.GetValue("max")?.ToString()?.Trim();
                if (
                    !int.TryParse(
                        maxRaw,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var maxVal
                    )
                    || maxVal <= 0
                )
                {
                    return null;
                }

                var targetValue = maxVal.ToString(CultureInfo.InvariantCulture);
                var minRaw = paramKey.GetValue("min")?.ToString()?.Trim();
                var revertIntValue =
                    int.TryParse(
                        defaultValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var defVal
                    ) && defVal > 0
                        ? defVal.ToString(CultureInfo.InvariantCulture)
                        : int.TryParse(
                            minRaw,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var minVal
                        ) && minVal > 0
                            ? minVal.ToString(CultureInfo.InvariantCulture)
                            : "1";

                var isIntOptimized =
                    int.TryParse(
                        currentValue,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out var curIntVal
                    ) && curIntVal == maxVal;

                return new NetworkLatencyParamStatus(
                    paramName,
                    currentValue,
                    TargetValue: targetValue,
                    RevertValue: revertIntValue,
                    IsOptimized: isIntOptimized
                );
            }

            default:
                return null;
        }
    }

    private static string? ResolveEnumRevertValue(
        RegistryKey enumKey,
        string? defaultValue,
        string fallbackRevert
    )
    {
        if (!string.IsNullOrWhiteSpace(defaultValue) && enumKey.GetValue(defaultValue) is not null)
            return defaultValue;

        if (enumKey.GetValue(fallbackRevert) is not null)
            return fallbackRevert;

        // Fall back to the highest non-zero numeric enum option.
        string? bestKey = null;
        var bestVal = int.MinValue;
        foreach (var optionKey in enumKey.GetValueNames())
        {
            if (string.Equals(optionKey, "0", StringComparison.Ordinal))
                continue;

            if (
                int.TryParse(
                    optionKey,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsed
                )
                && parsed > bestVal
            )
            {
                bestVal = parsed;
                bestKey = optionKey;
            }
        }

        return bestKey;
    }

    private static int? ReadNullableInt(object? value)
    {
        return value switch
        {
            int i => i,
            uint u => unchecked((int)u),
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint CbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpClassInstallHeader
    {
        public uint CbSize;
        public uint InstallFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpPropChangeParams
    {
        public SpClassInstallHeader ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
    private static partial nint SetupDiGetClassDevs(
        in Guid classGuid,
        nint enumerator,
        nint hwndParent,
        uint flags
    );

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInfo(
        nint deviceInfoSet,
        uint memberIndex,
        ref SpDevInfoData deviceInfoData
    );

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiGetDeviceRegistryProperty(
        nint deviceInfoSet,
        in SpDevInfoData deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        byte* propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize
    );

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiSetClassInstallParamsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetupDiSetClassInstallParams(
        nint deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        SpPropChangeParams* classInstallParams,
        uint classInstallParamsSize
    );

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiCallClassInstaller(
        uint installFunction,
        nint deviceInfoSet,
        ref SpDevInfoData deviceInfoData
    );

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [LibraryImport("cfgmgr32.dll")]
    private static partial uint CM_Get_DevNode_Status(
        out uint status,
        out uint problemNumber,
        uint dnDevInst,
        uint ulFlags
    );
}
