using System.Runtime.InteropServices;
using System.Text;
using Jeek.Avalonia.Localization;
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
    private const string ControlClassPath = @"SYSTEM\CurrentControlSet\Control\Class";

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

    internal static string NormalizeDriverImagePath(string? command) =>
        string.IsNullOrWhiteSpace(command) ? "" : command.Trim().Trim('"').Trim();

    private static string DriverImage(string name, string command)
    {
        var normalized = NormalizeDriverImagePath(command);
        return normalized.Length > 0 ? normalized : $@"System32\drivers\{name}.sys";
    }

    private static bool IsProtectedDriver(RegistryKey key, int effectiveStart, string path, bool refresh)
    {
        if (effectiveStart is not (StartBoot or StartSystem))
            return false;
        if (!StartupIdentity.IsValidWin32Path(path))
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

    private static bool IsOemInfName(string inf) =>
        inf.Length > 7
        && inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase)
        && inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
        && !inf.AsSpan(3, inf.Length - 7).ContainsAnyExceptInRange('0', '9');

    private static bool HasThirdPartyOwners(string[] owners, string? company)
    {
        const string database = @"SYSTEM\DriverDatabase";
        foreach (var inf in owners)
        {
            if (!IsOemInfName(inf))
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

    /// <summary>
    ///     Returns true when a driver has no <c>Owners</c>, or every owner is either a verified
    ///     third-party OEM package or an already-uninstalled <c>oem*.inf</c> package (absent from
    ///     both DriverDatabase and <c>%SystemRoot%\INF</c>). Any inbox INF, Microsoft/Xbox OEM
    ///     package, or unreadable/unverifiable installed package fails closed (returns false).
    /// </summary>
    internal static bool HasOnlyThirdPartyOrUninstalledOemOwners(RegistryKey key)
    {
        const string database = @"SYSTEM\DriverDatabase";
        try
        {
            var rawOwners = key.GetValue("Owners");
            if (rawOwners is null)
                return true;
            if (rawOwners is not string[] owners)
                return false;
            if (owners.Length == 0)
                return true;

            var infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            foreach (var rawInf in owners)
            {
                var inf = rawInf?.Trim() ?? "";
                if (!IsOemInfName(inf))
                    return false;

                using var fileKey = Registry.LocalMachine.OpenSubKey($@"{database}\DriverInfFiles\{inf}");
                var infPath = Path.Combine(infDir, inf);
                var infFileExists = File.Exists(infPath);

                if (fileKey is not null)
                {
                    if (fileKey.GetValue("Active") is not string id
                        || string.IsNullOrWhiteSpace(id)
                        || id.Contains('\\'))
                        return false;
                    using var package = Registry.LocalMachine.OpenSubKey($@"{database}\DriverPackages\{id}");
                    if (package?.GetValue("Provider") is not string provider || !FileSignatureInfo.IsVendor(provider))
                        return false;
                    if (infFileExists && !MatchesVendorInf(provider, File.ReadAllLines(infPath)))
                        return false;
                }
                else if (infFileExists)
                {
                    if (!IsThirdPartyStandaloneInf(File.ReadAllLines(infPath)))
                        return false;
                }
                // Otherwise: neither DriverDatabase nor %SystemRoot%\INF has this oem*.inf -> uninstalled OEM package.
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool SameVendor(string left, string right) =>
        string.Equals(string.Concat(left.Where(char.IsLetterOrDigit)), string.Concat(right.Where(char.IsLetterOrDigit)),
            StringComparison.OrdinalIgnoreCase);

    private static bool TryParseInfOwnership(
        string[] lines,
        out string? declaredProvider,
        out List<string> manufacturers,
        out Dictionary<string, List<string>> strings)
    {
        declaredProvider = null;
        manufacturers = [];
        strings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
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

        return declaredProvider is not null;
    }

    internal static bool MatchesVendorInf(string provider, string[] lines)
    {
        if (!FileSignatureInfo.IsVendor(provider))
            return false;

        if (!TryParseInfOwnership(lines, out var declaredProvider, out var manufacturers, out var strings)
            || declaredProvider is null)
            return false;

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

        return MatchesOwner(declaredProvider) && manufacturers.All(MatchesOwner);
    }

    private static bool IsThirdPartyStandaloneInf(string[] lines)
    {
        if (!TryParseInfOwnership(lines, out var declaredProvider, out var manufacturers, out var strings)
            || declaredProvider is null)
            return false;

        bool IsVendorValue(string value)
        {
            if (value.Length > 2 && value.StartsWith('%') && value.EndsWith('%'))
            {
                var token = value[1..^1];
                return !FileSignatureInfo.IsMicrosoftPublisher(token)
                    && strings.TryGetValue(token, out var values)
                    && values.Count > 0
                    && values.All(FileSignatureInfo.IsVendor);
            }
            return FileSignatureInfo.IsVendor(value);
        }

        return IsVendorValue(declaredProvider) && manufacturers.All(IsVendorValue);
    }

    internal static bool IsBuiltInWindowsResourceString(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        var text = rawValue.Trim();
        if (!text.StartsWith('@'))
            return false;

        var target = text[1..].TrimStart().Trim('"').Replace('/', '\\');
        var delimiterIndex = target.IndexOfAny([',', ';']);
        if (delimiterIndex >= 0)
            target = target[..delimiterIndex].Trim().Trim('"');

        if (target.Length == 0)
            return false;

        if (target.StartsWith(@"%SystemRoot%\", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"%windir%\", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith(@"syswow64\", StringComparison.OrdinalIgnoreCase))
            return true;

        // Inbox INF indirect strings, e.g. "@disk.inf,%disk_ServiceDesc%;Disk Driver".
        if (target.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
            && !target.Contains('\\')
            && !IsOemInfName(target))
            return true;

        var expanded = StartupIdentity.ExpandPath(target);
        if (StartupIdentity.IsValidWin32Path(expanded))
        {
            var systemRoot = (Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows")
                .TrimEnd('\\') + @"\";
            if (expanded.StartsWith(systemRoot, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool HasBuiltInWindowsMetadata(RegistryKey key)
    {
        try
        {
            var rawDisplayName = key.GetValue("DisplayName", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (IsBuiltInWindowsResourceString(rawDisplayName))
                return true;

            var rawDescription = key.GetValue("Description", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (IsBuiltInWindowsResourceString(rawDescription))
                return true;

            return false;
        }
        catch
        {
            // Fail closed if metadata cannot be read.
            return true;
        }
    }

    internal static bool IsUnderSystemDriversDirectory(string expandedPath)
    {
        if (!StartupIdentity.IsValidWin32Path(expandedPath))
            return false;

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var driversDir = Path.GetFullPath(Path.Combine(systemRoot, "System32", "drivers"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return expandedPath.StartsWith(driversDir, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DriverDeleteGuardContext
    {
        private bool _classFiltersLoaded;
        private bool _classFiltersFailed;
        private HashSet<string>? _classFilterDrivers;

        private bool _activeDepsLoaded;
        private bool _activeDepsFailed;
        private HashSet<string>? _activeServiceDependencies;

        public bool IsClassFilterDriver(string driverName)
        {
            EnsureClassFiltersLoaded();
            return _classFiltersFailed || (_classFilterDrivers?.Contains(driverName) ?? false);
        }

        public bool IsActiveServiceDependency(string serviceName)
        {
            EnsureActiveDependenciesLoaded();
            return _activeDepsFailed || (_activeServiceDependencies?.Contains(serviceName) ?? false);
        }

        private void EnsureClassFiltersLoaded()
        {
            if (_classFiltersLoaded)
                return;
            _classFiltersLoaded = true;

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var classRoot = Registry.LocalMachine.OpenSubKey(ControlClassPath);
                if (classRoot is null)
                {
                    _classFiltersFailed = true;
                    return;
                }

                foreach (var classGuid in classRoot.GetSubKeyNames())
                {
                    try
                    {
                        using var classKey = classRoot.OpenSubKey(classGuid);
                        if (classKey is null)
                            continue;
                        CollectMultiStringValues(classKey.GetValue("UpperFilters"), result);
                        CollectMultiStringValues(classKey.GetValue("LowerFilters"), result);
                    }
                    catch
                    {
                        // Skip individual unreadable class subkeys.
                    }
                }

                _classFilterDrivers = result;
            }
            catch
            {
                _classFiltersFailed = true;
            }
        }

        private void EnsureActiveDependenciesLoaded()
        {
            if (_activeDepsLoaded)
                return;
            _activeDepsLoaded = true;

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var servicesRoot = Registry.LocalMachine.OpenSubKey(ServicesPath);
                if (servicesRoot is null)
                {
                    _activeDepsFailed = true;
                    return;
                }

                foreach (var otherName in servicesRoot.GetSubKeyNames())
                {
                    try
                    {
                        using var otherKey = servicesRoot.OpenSubKey(otherName);
                        if (otherKey?.GetValue("Start") is not int otherStart
                            || otherStart is < 0 or >= StartDisabled)
                            continue;

                        CollectMultiStringValues(otherKey.GetValue("DependOnService"), result, exclude: otherName);
                    }
                    catch
                    {
                        // Skip individual unreadable service keys.
                    }
                }

                _activeServiceDependencies = result;
            }
            catch
            {
                _activeDepsFailed = true;
            }
        }

        private static void CollectMultiStringValues(object? rawValue, HashSet<string> target, string? exclude = null)
        {
            if (rawValue is string[] list)
            {
                foreach (var entry in list)
                    Add(entry, target, exclude);
            }
            else if (rawValue is string single)
            {
                Add(single, target, exclude);
            }

            static void Add(string? value, HashSet<string> set, string? excludeName)
            {
                var trimmed = value?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                    return;
                if (excludeName is not null && trimmed.Equals(excludeName, StringComparison.OrdinalIgnoreCase))
                    return;
                set.Add(trimmed);
            }
        }
    }

    private static bool CanDeleteProtectedOrphanedDriver(
        RegistryKey key,
        string name,
        bool hasExplicitImagePath,
        string expandedPath,
        DriverDeleteGuardContext guardContext)
    {
        // Hard protection red lines:
        // 1. No explicit ImagePath (inferred only from System32\drivers\<name>.sys).
        if (!hasExplicitImagePath)
            return false;

        // 2. Path cannot resolve to a regular Win32 path or file is not confirmed missing.
        if (!StartupIdentity.IsValidWin32Path(expandedPath)
            || !StartupIdentity.IsMissingTarget(expandedPath))
            return false;

        // 3. Owners contains any inbox/non-third-party/Microsoft/Xbox package.
        if (!HasOnlyThirdPartyOrUninstalledOemOwners(key))
            return false;

        // 4. Built-in Windows resource metadata, currently running, class filter, or active service dependency.
        if (HasBuiltInWindowsMetadata(key))
            return false;
        if (ServiceRuntime.IsRunning(name))
            return false;
        if (guardContext.IsClassFilterDriver(name))
            return false;
        if (guardContext.IsActiveServiceDependency(name))
            return false;

        return true;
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
            var guardContext = new DriverDeleteGuardContext();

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

                    if (ReadServiceEntry(key, name, runStates, guardContext, refresh: false) is { } entry)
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

    internal static RawStartupEntry? ScanSingle(string serviceName, bool refresh = false)
    {
        if (string.IsNullOrWhiteSpace(serviceName))
            return null;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            return key is null
                ? null
                : ReadServiceEntry(key, serviceName, runStates: null, new DriverDeleteGuardContext(), refresh);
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
        ServiceRunStateSnapshot? runStates,
        DriverDeleteGuardContext guardContext,
        bool refresh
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

        var hasExplicitImagePath = NormalizeDriverImagePath(registeredImagePath).Length > 0;

        // Many drivers, Windows' own among them, register no ImagePath at all; the
        // loader then uses System32\drivers\<service name>.sys by convention. Without
        // this default the entry has no file, so it can neither be shown in Explorer
        // nor signature-checked, and Windows drivers end up listed as unsigned.
        var imagePath = isDriver ? DriverImage(name, registeredImagePath)
            : StartupIdentity.ExtractImagePath(registeredImagePath);
        var expandedImagePath = StartupIdentity.ExpandPath(imagePath);

        var rawDisplayName = ResolveIndirectString(key.GetValue("DisplayName") as string);
        var displayName = !string.IsNullOrWhiteSpace(rawDisplayName) && rawDisplayName[0] != '@'
            ? rawDisplayName.Trim()
            : null;

        // Also protect a disabled driver whose saved mode would restore Boot/System.
        var effectiveStart = isDriver && start == StartDisabled ? StartupLocalState.RecallServiceStart(name) : start;
        var protectedDriver = isDriver && IsProtectedDriver(key, effectiveStart, expandedImagePath, refresh);

        StartupDeleteTarget? deleteTarget;
        string? readOnlyReasonKey = null;
        if (!isDriver)
        {
            deleteTarget = new ServiceDeleteTarget(name);
        }
        else if (protectedDriver)
        {
            if (CanDeleteProtectedOrphanedDriver(key, name, hasExplicitImagePath, expandedImagePath, guardContext))
            {
                var loadOrderGroup = (key.GetValue("Group") as string)?.Trim();
                deleteTarget = new ServiceDeleteTarget(
                    name,
                    RequiresHighRiskBootDriverConfirmation: IsUnderSystemDriversDirectory(expandedImagePath),
                    BootDriverStartType: effectiveStart,
                    LoadOrderGroup: string.IsNullOrEmpty(loadOrderGroup) ? null : loadOrderGroup
                );
                readOnlyReasonKey = "StartupStatusBootCriticalOrphanDeletable";
            }
            else
            {
                deleteTarget = null;
                readOnlyReasonKey = "StartupStatusBootCritical";
            }
        }
        else if (effectiveStart is StartBoot or StartSystem
            && StartupIdentity.IsMissingTarget(expandedImagePath)
            && (ServiceRuntime.IsRunning(name)
                || guardContext.IsClassFilterDriver(name)
                || guardContext.IsActiveServiceDependency(name)))
        {
            deleteTarget = null;
        }
        else
        {
            deleteTarget = new ServiceDeleteTarget(name);
        }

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
            ReadOnlyReasonKey = readOnlyReasonKey,
            RestoreState = start.ToString(),
            DeleteTarget = deleteTarget,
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

    internal static int ReadLaunchProtectedRaw(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ServicesPath}\{serviceName}");
            return key?.GetValue("LaunchProtected") is int value && value > 0 ? value : 0;
        }
        catch
        {
            return 0;
        }
    }

    internal static string? DescribeLaunchProtected(int launchProtected) =>
        launchProtected switch
        {
            1 => "Windows (1)",
            2 => "WindowsLight (2)",
            3 => "AntimalwareLight (3)",
            > 0 => $"PPL ({launchProtected})",
            _ => null,
        };

    /// <summary>Applies a start type, returning false with a localized reason when it could not be written.</summary>
    public static bool SetStartMode(string serviceName, int start, out string? error)
    {
        error = null;
        var launchProtected = ReadLaunchProtectedRaw(serviceName);

        try
        {
            var service = new WindowsService(serviceName);
            if (service.SetStartModeDetailed((WindowsService.StartMode)start, out var detail))
                return true;

            var detailText = string.IsNullOrWhiteSpace(detail) ? $"start={start}" : detail;
            Log.ZLogWarning(
                $"Failed to set start mode for service {serviceName} (start={start}, LaunchProtected={launchProtected}): {detailText}"
            );

            error = launchProtected > 0
                ? string.Format(
                    Localizer.Get("StartupErrorServiceSetStartPplProtected"),
                    DescribeLaunchProtected(launchProtected),
                    detailText
                )
                : string.Format(
                    Localizer.Get("StartupErrorServiceSetStartFailed"),
                    serviceName,
                    start,
                    detailText
                );
            return false;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to set start mode for service {serviceName}");
            error = string.Format(
                Localizer.Get("StartupErrorServiceSetStartFailed"),
                serviceName,
                start,
                ErrorInfo.Describe(ex)
            );
            return false;
        }
    }

    /// <summary>Stops if needed and deletes an orphaned service or deletable orphaned driver registration.</summary>
    public static StartupDeleteResult Delete(string serviceName)
    {
        var launchProtected = ReadLaunchProtectedRaw(serviceName);

        try
        {
            if (ServiceRuntime.IsRunning(serviceName))
            {
                var stop = ServiceRuntime.Stop(serviceName, ServiceRuntime.DefaultTimeout);
                if (!stop.IsStopped)
                {
                    var stopError = FormatStopFailure(stop, launchProtected);
                    Log.ZLogWarning(
                        $"Cannot delete service {serviceName} because stopping failed (outcome={stop.Outcome}, LaunchProtected={launchProtected}): {stop.Error}"
                    );
                    return StartupDeleteResult.Fail(stopError);
                }
            }

            foreach (var instance in ServiceRuntime.FindUserServiceInstances(serviceName))
                ServiceRuntime.Stop(instance, ServiceRuntime.DefaultTimeout);

            var service = new WindowsService(serviceName);
            var deleteResult = service.DeleteDetailed();
            var technical = deleteResult.DescribeTechnical();

            if (deleteResult.IsDeleted)
            {
                StartupLocalState.ForgetServiceStart(serviceName);
                return StartupDeleteResult.Ok();
            }

            if (deleteResult.IsMarkedForDelete)
            {
                Log.ZLogInformation(
                    $"Service registration {serviceName} was marked for deletion on reboot ({technical})"
                );
                StartupLocalState.ForgetServiceStart(serviceName);
                return FormatDeleteOutcome(deleteResult, launchProtected);
            }

            Log.ZLogWarning(
                $"Failed to delete service registration {serviceName} (outcome={deleteResult.Outcome}, LaunchProtected={launchProtected}): {technical}"
            );
            return FormatDeleteOutcome(deleteResult, launchProtected);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete service registration {serviceName}");
            return StartupDeleteResult.Fail(
                string.Format(
                    Localizer.Get("StartupErrorServiceDeleteFailed"),
                    ErrorInfo.Describe(ex)
                )
            );
        }
    }

    internal static StartupDeleteResult FormatDeleteOutcome(
        WindowsService.ServiceDeleteResult result,
        int launchProtected)
    {
        if (result.IsDeleted)
            return StartupDeleteResult.Ok();

        var technical = result.DescribeTechnical();
        if (result.IsMarkedForDelete)
        {
            var warning = string.IsNullOrEmpty(technical)
                ? Localizer.Get("StartupDeletePendingRebootWarning")
                : string.Format(Localizer.Get("StartupDeletePendingRebootWarningDetail"), technical);
            return StartupDeleteResult.MarkedForDelete(warning);
        }

        var pplLabel = DescribeLaunchProtected(launchProtected);
        if (result.Outcome == WindowsService.ServiceDeleteOutcome.AccessDenied)
        {
            var message = pplLabel is not null
                ? string.Format(Localizer.Get("StartupErrorServiceDeletePplProtected"), pplLabel, technical)
                : string.Format(Localizer.Get("StartupErrorServiceDeleteAccessDenied"), technical);
            return StartupDeleteResult.Fail(message);
        }

        if (pplLabel is not null)
        {
            return StartupDeleteResult.Fail(
                string.Format(Localizer.Get("StartupErrorServiceDeletePplProtected"), pplLabel, technical)
            );
        }

        return StartupDeleteResult.Fail(
            string.Format(
                Localizer.Get("StartupErrorServiceDeleteFailed"),
                string.IsNullOrEmpty(technical) ? "Unknown error" : technical
            )
        );
    }

    private static string FormatStopFailure(ServiceStopResult stop, int launchProtected)
    {
        var baseMessage = stop.Outcome switch
        {
            ServiceStopOutcome.HasRunningDependents => string.Format(
                Localizer.Get("StartupErrorServiceDeleteHasDependents"),
                string.Join(", ", stop.RunningDependents.Take(3))
                    + (stop.RunningDependents.Count > 3 ? "…" : "")
            ),
            ServiceStopOutcome.CannotStop => Localizer.Get("StartupErrorServiceDeleteCannotStop"),
            ServiceStopOutcome.TimedOut => Localizer.Get("StartupErrorServiceDeleteStopTimedOut"),
            _ => string.Format(
                Localizer.Get("StartupErrorServiceDeleteStopFailed"),
                stop.Error ?? ""
            ),
        };

        var pplLabel = DescribeLaunchProtected(launchProtected);
        if (pplLabel is not null
            && stop.Outcome is ServiceStopOutcome.CannotStop or ServiceStopOutcome.Failed)
        {
            return string.Format(
                Localizer.Get("StartupErrorServiceDeletePplProtected"),
                pplLabel,
                baseMessage
            );
        }

        return baseMessage;
    }
}
