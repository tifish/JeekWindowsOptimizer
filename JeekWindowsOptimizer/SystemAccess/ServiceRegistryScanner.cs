using System.Runtime.InteropServices;
using System.Text;
using JeekTools;
using JeekWindowsOptimizer.Startup;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Enumerates services and drivers straight from
///     <c>HKLM\SYSTEM\CurrentControlSet\Services</c>. WMI is avoided here on purpose: a machine has
///     several hundred of these, a <c>Win32_Service</c> query costs far more per row, and it omits
///     drivers and user-service templates entirely.
/// </summary>
public static class ServiceRegistryScanner
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ServiceRegistryScanner));

    private const string ServicesPath = @"SYSTEM\CurrentControlSet\Services";

    // Service type bits from the SERVICE_* constants.
    private const int KernelDriver = 0x01;
    private const int FileSystemDriver = 0x02;
    private const int Recognizer = 0x08;
    private const int OwnProcess = 0x10;
    private const int ShareProcess = 0x20;
    private const int UserOwnProcess = 0x50;
    private const int UserShareProcess = 0x60;

    private const int StartBoot = 0;
    private const int StartSystem = 1;
    private const int StartDisabled = 4;

    internal static int ReadMutableStart(StartupItem item, int restoreStart)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{item.Name}");
        if (key?.GetValue("Type") is not int type || key.GetValue("Start") is not int start
            || start is < 0 or > StartDisabled)
            throw new InvalidOperationException(Jeek.Avalonia.Localization.Localizer.Get("StartupRegistrationChanged"));
        var isDriver = type is KernelDriver or FileSystemDriver or Recognizer;
        var command = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        if (isDriver != (item.Kind == StartupItemKind.Driver) || command != item.Command)
            throw new InvalidOperationException(Jeek.Avalonia.Localization.Localizer.Get("StartupRegistrationChanged"));
        if (isDriver)
        {
            var path = StartupIdentity.ExpandPath(DriverImage(item.Name, command));
            if (!string.Equals(path, item.ImagePath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Jeek.Avalonia.Localization.Localizer.Get("StartupRegistrationChanged"));
            if (IsProtectedDriver(key, start == StartDisabled ? restoreStart : start, path, refresh: true))
                throw new InvalidOperationException(Jeek.Avalonia.Localization.Localizer.Get("StartupStatusBootCritical"));
        }
        return start;
    }

    private static string DriverImage(string name, string command) =>
        StartupIdentity.ExtractImagePath(string.IsNullOrWhiteSpace(command)
            ? $@"System32\drivers\{name}.sys" : command);

    private static bool IsProtectedDriver(RegistryKey key, int effectiveStart, string path, bool refresh)
    {
        if (effectiveStart is not (StartBoot or StartSystem))
            return false;
        if (!Path.IsPathFullyQualified(path))
            return true;
        try
        {
            var missing = StartupIdentity.IsMissingTarget(path);
            var signature = missing ? null : FileSignatureInfo.Get(path, refresh);
            if (signature is { IsThirdParty: false })
                return true;

            // A signed standalone driver may have no package. For a missing image,
            // every owner must independently establish third-party provenance.
            var owners = key.GetValue("Owners");
            if (owners is null)
                return missing;
            return owners is not string[] { Length: > 0 } names
                || !HasThirdPartyOwners(names, signature?.CompanyName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    private static bool HasThirdPartyOwners(string[] owners, string? company)
    {
        const string database = @"SYSTEM\DriverDatabase";
        foreach (var inf in owners)
        {
            if (inf.Length <= 7 || !inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase)
                || !inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
                || inf.AsSpan(3, inf.Length - 7).ContainsAnyExceptInRange('0', '9'))
                return false;
            using var file = Registry.LocalMachine.OpenSubKey($@"{database}\DriverInfFiles\{inf}");
            if (file?.GetValue("Active") is not string id || string.IsNullOrWhiteSpace(id) || id.Contains('\\'))
                return false;
            using var package = Registry.LocalMachine.OpenSubKey($@"{database}\DriverPackages\{id}");
            if (package?.GetValue("Provider") is not string provider || !FileSignatureInfo.IsVendor(provider)
                || (!string.IsNullOrWhiteSpace(company) && !SameVendor(company, provider)))
                return false;

            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", inf);
            if (!MatchesVendorInf(provider, File.ReadAllLines(path)))
                return false;
        }
        return true;
    }

    private static bool SameVendor(string left, string right) =>
        string.Equals(string.Concat(left.Where(char.IsLetterOrDigit)), string.Concat(right.Where(char.IsLetterOrDigit)),
            StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesVendorInf(string provider, string[] lines)
    {
        if (!FileSignatureInfo.IsVendor(provider))
            return false;

        string? declaredProvider = null;
        var manufacturers = new List<string>();
        var strings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var section = "";
        foreach (var line in lines)
        {
            if (line.Contains('\0') || line.Contains('\uFFFD'))
                return false;
            // Copyright notices often live in comments. Ordinary device and disk
            // descriptions outside ownership fields do not identify the publisher.
            if ((line.Contains("Copyright", StringComparison.OrdinalIgnoreCase) || line.Contains('©'))
                && FileSignatureInfo.HasMicrosoftBrand(line))
                return false;

            var entry = line.Split(';', 2)[0].Trim();
            if (entry.Length == 0)
                continue;
            if (entry.StartsWith('['))
            {
                if (!entry.EndsWith(']'))
                    return false;
                section = entry[1..^1].Trim().ToUpperInvariant();
                continue;
            }

            var fields = entry.Split('=', 2, StringSplitOptions.TrimEntries);
            var key = fields[0].Trim('"');
            if (section == "MANUFACTURER")
                manufacturers.Add(key);
            else if (section == "VERSION" && key.Equals("Provider", StringComparison.OrdinalIgnoreCase))
            {
                if (declaredProvider is not null || fields.Length != 2)
                    return false;
                declaredProvider = fields[1].Trim('"');
            }
            else if (fields.Length == 2 && (section == "STRINGS" || section.StartsWith("STRINGS.", StringComparison.Ordinal)))
            {
                if (!strings.TryGetValue(key, out var values))
                    strings[key] = values = [];
                values.Add(fields[1].Trim('"'));
            }
        }

        // Require every localized expansion to agree with the database. An
        // unresolved token or an explicit Microsoft alias cannot establish ownership.
        bool MatchesOwner(string value)
        {
            if (value.Length > 2 && value.StartsWith('%') && value.EndsWith('%'))
            {
                var token = value[1..^1];
                return !FileSignatureInfo.IsMicrosoftPublisher(token)
                    && strings.TryGetValue(token, out var values) && values.All(MatchesLiteral);
            }
            return MatchesLiteral(value);
        }

        bool MatchesLiteral(string value) => provider.Equals(value, StringComparison.OrdinalIgnoreCase);

        return declaredProvider is not null && MatchesOwner(declaredProvider) && manufacturers.All(MatchesOwner);
    }

    public static List<RawStartupEntry> Scan()
    {
        var entries = new List<RawStartupEntry>();

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(ServicesPath);
            if (root is null)
                return entries;

            var names = root.GetSubKeyNames();
            var templates = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var runStates = ServiceRuntime.SnapshotRunStates();

            foreach (var name in names)
            {
                try
                {
                    // Per-user service instances (e.g. CDPUserSvc_4a2b1) are spawned from a
                    // template and come and go with each logon session. Deciding on the template
                    // is what the user means; the instances would churn the ledger forever.
                    if (IsUserServiceInstance(name, templates))
                        continue;

                    using var key = root.OpenSubKey(name);
                    if (key is null)
                        continue;

                    if (ReadServiceEntry(key, name, runStates) is { } entry)
                        entries.Add(entry);
                }
                catch (Exception ex)
                {
                    Log.ZLogWarning(ex, $"Failed to read service registration {name}");
                    StartupScanIssues.Report($@"HKLM\{ServicesPath}\{name}", ex);
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate services");
            StartupScanIssues.Report($@"HKLM\{ServicesPath}", ex);
        }

        return entries;
    }

    internal static RawStartupEntry? ScanSingle(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return null;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            return key is null ? null : ReadServiceEntry(key, serviceName, runStates: null);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read service registration {serviceName}");
            StartupScanIssues.Report($@"HKLM\{ServicesPath}\{serviceName}", ex);
            return null;
        }
    }

    private static RawStartupEntry? ReadServiceEntry(
        RegistryKey key,
        string name,
        ServiceRunStateSnapshot? runStates
    )
    {
        if (key.GetValue("Type") is not int type)
            return null;

        var isDriver = type is KernelDriver or FileSystemDriver or Recognizer;
        var isService = (type & (OwnProcess | ShareProcess)) != 0
            || type is UserOwnProcess or UserShareProcess;
        if (!isDriver && !isService)
            return null;

        var start = key.GetValue("Start") as int? ?? StartDisabled;
        var registeredImagePath = key.GetValue(
            "ImagePath",
            null,
            RegistryValueOptions.DoNotExpandEnvironmentNames
        ) as string ?? "";

        // Many drivers, Windows' own among them, register no ImagePath at all; the
        // loader then uses System32\drivers\<service name>.sys by convention. Without
        // this default the entry has no file, so it can neither be shown in Explorer
        // nor signature-checked, and Windows drivers end up listed as unsigned.
        var imagePath = isDriver ? DriverImage(name, registeredImagePath)
            : StartupIdentity.ExtractImagePath(registeredImagePath);

        var rawDisplayName = ResolveIndirectString(key.GetValue("DisplayName") as string);
        var displayName = !string.IsNullOrWhiteSpace(rawDisplayName) && rawDisplayName[0] != '@'
            ? rawDisplayName.Trim()
            : null;

        // Also protect a disabled driver whose saved mode would restore Boot/System.
        var effectiveStart = isDriver && start == StartDisabled ? StartupLocalState.RecallServiceStart(name) : start;
        var protectedDriver = isDriver && IsProtectedDriver(key, effectiveStart,
            StartupIdentity.ExpandPath(imagePath), refresh: false);

        ServiceRuntimeSnapshot? serviceRuntime = null;
        if (!isDriver)
        {
            var isUserTemplate = type is UserOwnProcess or UserShareProcess;
            var delayed = (key.GetValue("DelayedAutostart") as int? ?? 0) != 0;
            var triggerStart = HasTriggerInfo(key);
            var runState = runStates is not null
                ? runStates.GetState(name, isUserTemplate)
                : ServiceRuntime.GetRunState(name, isUserTemplate);
            serviceRuntime = new ServiceRuntimeSnapshot(
                ToStartMode(start),
                delayed,
                triggerStart,
                runState
            );
        }

        return new RawStartupEntry
        {
            Kind = isDriver ? StartupItemKind.Driver : StartupItemKind.Service,
            Name = name,
            // Services always use their own DisplayName (or service key name) rather than
            // the host binary's FileDescription, otherwise svchost/nssm services all collide.
            DisplayName = displayName ?? (isDriver ? null : name),
            Location = $@"HKLM\{ServicesPath}\{name}",
            Command = registeredImagePath,
            ImagePath = imagePath,
            IsEnabled = start != StartDisabled,
            CanToggle = !protectedDriver,
            ReadOnlyReasonKey = protectedDriver ? "StartupStatusBootCritical" : null,
            RestoreState = start.ToString(),
            DeleteTarget = protectedDriver ? null : new ServiceDeleteTarget(name),
            ServiceRuntime = serviceRuntime,
        };
    }

    internal static bool IsUserServiceTemplate(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            return key?.GetValue("Type") is int type && type is UserOwnProcess or UserShareProcess;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     True for names like <c>CDPUserSvc_4a2b1</c> whose template <c>CDPUserSvc</c> also exists.
    /// </summary>
    private static bool IsUserServiceInstance(string name, HashSet<string> allNames) =>
        ServiceRuntime.TryExtractUserServiceTemplate(name, out var template)
        && allNames.Contains(template);

    /// <summary>
    ///     Resolves a display name of the form <c>@%SystemRoot%\system32\foo.dll,-123</c> into real
    ///     text. Falls back to the raw value, which is still better than showing nothing.
    /// </summary>
    public static string? ResolveIndirectString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value[0] != '@')
            return value;

        try
        {
            var buffer = new StringBuilder(1024);
            if (SHLoadIndirectString(value, buffer, (uint)buffer.Capacity, 0) == 0)
            {
                var resolved = buffer.ToString();
                if (resolved.Length > 0)
                    return resolved;
            }
        }
        catch
        {
            // Fall through to the raw value.
        }

        return value;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(
        string pszSource,
        StringBuilder pszOutBuf,
        uint cchOutBuf,
        nint ppvReserved
    );

    /// <summary>Reads a single service's live startup type and running state after an apply.</summary>
    public static ServiceRuntimeSnapshot? ReadRuntimeSnapshot(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            if (key is null)
                return null;

            var type = key.GetValue("Type") as int? ?? 0;
            var start = key.GetValue("Start") as int? ?? StartDisabled;
            var delayed = (key.GetValue("DelayedAutostart") as int? ?? 0) != 0;
            var triggerStart = HasTriggerInfo(key);
            var isUserTemplate = type is UserOwnProcess or UserShareProcess;
            var runState = ServiceRuntime.GetRunState(serviceName, isUserTemplate);
            if (runState == StartupServiceRunState.Unknown)
                runState = StartupServiceRunState.Stopped;

            return new ServiceRuntimeSnapshot(ToStartMode(start), delayed, triggerStart, runState);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read runtime snapshot for service {serviceName}");
            return null;
        }
    }

    /// <summary>The raw Start value of a service, for diagnostics.</summary>
    public static string DescribeStartValue(string serviceName)
    {
        var path = $@"HKLM\{ServicesPath}\{serviceName}\Start";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            return key is null
                ? $"{path}: (service key missing)"
                : $"{path} = {key.GetValue("Start")?.ToString() ?? "(missing)"}";
        }
        catch (Exception ex)
        {
            return $"{path}: {ErrorInfo.Describe(ex)}";
        }
    }

    private static bool HasTriggerInfo(RegistryKey serviceKey)
    {
        try
        {
            using var triggerKey = serviceKey.OpenSubKey("TriggerInfo");
            return triggerKey is not null && triggerKey.SubKeyCount > 0;
        }
        catch
        {
            return false;
        }
    }

    private static StartupServiceStartMode ToStartMode(int start) =>
        start switch
        {
            0 => StartupServiceStartMode.Boot,
            1 => StartupServiceStartMode.System,
            2 => StartupServiceStartMode.Automatic,
            3 => StartupServiceStartMode.Manual,
            _ => StartupServiceStartMode.Disabled,
        };

    /// <summary>Applies a start type, returning false with a reason when it could not be written.</summary>
    public static bool SetStartMode(string serviceName, int start, out string? error)
    {
        error = null;

        try
        {
            var service = new WindowsService(serviceName);
            if (service.SetStartMode((WindowsService.StartMode)start))
                return true;

            error = $"ChangeServiceConfig({serviceName}, start={start}) failed.";
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to set start mode for service {serviceName}");
            error = $"{serviceName} start={start}: {ErrorInfo.Describe(ex)}";
            return false;
        }
    }

    /// <summary>Stops if needed and deletes an orphaned service or unprotected driver registration.</summary>
    public static bool Delete(string serviceName, out string? error)
    {
        error = null;

        try
        {
            if (ServiceRuntime.IsRunning(serviceName))
            {
                var stop = ServiceRuntime.Stop(serviceName, ServiceRuntime.DefaultTimeout);
                if (!stop.IsStopped)
                {
                    error = stop.Outcome switch
                    {
                        ServiceStopOutcome.HasRunningDependents =>
                            $"Still running with dependent services: {string.Join(", ", stop.RunningDependents.Take(3))}",
                        ServiceStopOutcome.CannotStop =>
                            "The service is still running and cannot be stopped.",
                        ServiceStopOutcome.TimedOut =>
                            "Timed out waiting for the service to stop.",
                        _ => stop.Error ?? "The service could not be stopped.",
                    };
                    return false;
                }
            }

            foreach (var instance in ServiceRuntime.FindUserServiceInstances(serviceName))
                ServiceRuntime.Stop(instance, ServiceRuntime.DefaultTimeout);

            var service = new WindowsService(serviceName);
            if (!service.Delete())
            {
                error = "The service registration could not be deleted.";
                return false;
            }

            StartupLocalState.ForgetServiceStart(serviceName);
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete service registration {serviceName}");
            error = $"{serviceName}: {ErrorInfo.Describe(ex)}";
            return false;
        }
    }
}
