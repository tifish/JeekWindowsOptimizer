using JeekTools;
using JeekWindowsOptimizer.Startup;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Reads and toggles the Run-style logon entries, and the <c>StartupApproved</c> switches that
///     Task Manager and the Settings app use to enable and disable them.
///     <para>
///         Disabling goes through <c>StartupApproved</c> rather than deleting or moving the Run
///         value. The registration stays where the owning program expects it, the state matches what
///         Task Manager shows, and re-enabling is exact. Relocating entries to a private "disabled"
///         key, the way older tools did, loses both of those.
///     </para>
/// </summary>
public static class StartupRegistryScanner
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(StartupRegistryScanner));

    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunOncePath = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";
    private const string PolicyRunPath =
        @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run";
    private const string ApprovedRoot =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    /// <summary>A Run-style key plus the StartupApproved key that switches its entries on and off.</summary>
    private sealed record RunLocation(
        RegistryHive Hive,
        RegistryView View,
        string SubKey,
        string? ApprovedSubKey,
        bool PolicyManaged,
        StartupItemKind Kind = StartupItemKind.LogonRegistry
    )
    {
        public string DisplayPath =>
            $"{(Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}\\{SubKey}"
            + (View == RegistryView.Registry32 ? " (32-bit)" : "");
    }

    private static IEnumerable<RunLocation> Locations()
    {
        // Run32 is the StartupApproved key for entries that live in the 32-bit registry view.
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry64, RunPath, "Run", false);
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry32, RunPath, "Run32", false);
        yield return new(RegistryHive.CurrentUser, RegistryView.Registry64, RunPath, "Run", false);
        yield return new(RegistryHive.CurrentUser, RegistryView.Registry32, RunPath, "Run32", false);

        // RunOnce is its own group. It is a different thing from Run: Windows removes the value as
        // it runs it, so these entries are one-shot leftovers of an install or update rather than
        // something that starts with the machine every day, and lumping them together made a
        // permanent allow-list decision look due for an entry that deletes itself.
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry64, RunOncePath, null, false,
            StartupItemKind.RunOnce);
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry32, RunOncePath, null, false,
            StartupItemKind.RunOnce);
        yield return new(RegistryHive.CurrentUser, RegistryView.Registry64, RunOncePath, null, false,
            StartupItemKind.RunOnce);
        yield return new(RegistryHive.CurrentUser, RegistryView.Registry32, RunOncePath, null, false,
            StartupItemKind.RunOnce);

        // Policy-driven entries are managed by an administrator or by Group Policy; the app shows
        // them but will not fight the policy engine over them.
        yield return new(RegistryHive.LocalMachine, RegistryView.Registry64, PolicyRunPath, null, true);
        yield return new(RegistryHive.CurrentUser, RegistryView.Registry64, PolicyRunPath, null, true);
    }

    public static List<RawStartupEntry> Scan()
    {
        var entries = new List<RawStartupEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var location in Locations())
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(location.Hive, location.View);
                using var key = baseKey.OpenSubKey(location.SubKey);
                if (key is null)
                    continue;

                using var approvedBaseKey = location.ApprovedSubKey is not null
                    ? RegistryKey.OpenBaseKey(location.Hive, RegistryView.Registry64)
                    : null;
                using var approvedKey = TryOpenApprovedKey(approvedBaseKey, location);

                foreach (var valueName in key.GetValueNames())
                {
                    if (string.IsNullOrEmpty(valueName))
                        continue;

                    var command = key.GetValue(valueName) as string ?? "";
                    if (string.IsNullOrWhiteSpace(command))
                        continue;

                    // HKCU\...\Run is shared between 64-bit and 32-bit views, whereas
                    // HKLM\...\Run and HKLM\...\WOW6432Node\...\Run are distinct keys that both run.
                    var viewTag = location.Hive == RegistryHive.LocalMachine ? location.View.ToString() : "";
                    if (!seen.Add($"{location.Hive}|{viewTag}|{location.SubKey}|{valueName}|{command}"))
                        continue;

                    var enabled = ReadApprovedEnabled(approvedKey, location, valueName);

                    entries.Add(
                        new RawStartupEntry
                        {
                            Kind = location.Kind,
                            Name = valueName,
                            Location = location.DisplayPath,
                            Command = command,
                            ImagePath = StartupIdentity.ExtractImagePath(command),
                            IsEnabled = enabled,
                            CanToggle = !location.PolicyManaged && location.ApprovedSubKey is not null,
                            ReadOnlyReasonKey = location.PolicyManaged
                                ? "StartupStatusPolicyManaged"
                                : location.ApprovedSubKey is null
                                    ? "StartupStatusRunOnce"
                                    : null,
                            RestoreState = Handle(location, valueName),
                            DeleteTarget = location.PolicyManaged
                                ? null
                                : new RegistryValueDeleteTarget(
                                    location.Hive,
                                    location.View,
                                    location.SubKey,
                                    valueName,
                                    location.ApprovedSubKey
                                ),
                        }
                    );
                }
            }
            catch (Exception ex)
            {
                Log.ZLogWarning(ex, $"Failed to read startup entries from {location.DisplayPath}");
                StartupScanIssues.Report(location.DisplayPath, ex);
            }
        }

        return entries;
    }

    private static string Handle(RunLocation location, string valueName) =>
        $"{location.Hive}|{location.View}|{location.ApprovedSubKey}|{valueName}";

    private static bool TryParseHandle(
        string? handle,
        out RegistryHive hive,
        out RegistryView view,
        out string approvedSubKey,
        out string valueName
    )
    {
        hive = RegistryHive.CurrentUser;
        view = RegistryView.Registry64;
        approvedSubKey = "";
        valueName = "";

        var parts = handle?.Split('|', 4);
        if (parts is not { Length: 4 })
            return false;
        if (!Enum.TryParse(parts[0], out hive) || !Enum.TryParse(parts[1], out view))
            return false;
        if (parts[2].Length == 0)
            return false;

        approvedSubKey = parts[2];
        valueName = parts[3];
        return valueName.Length > 0;
    }

    private static RegistryKey? TryOpenApprovedKey(RegistryKey? baseKey, RunLocation location)
    {
        if (baseKey is null || location.ApprovedSubKey is null)
            return null;

        try
        {
            return baseKey.OpenSubKey($@"{ApprovedRoot}\{location.ApprovedSubKey}");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open StartupApproved key {location.ApprovedSubKey}");
            StartupScanIssues.Report(ApprovedDisplayPath(location.Hive, location.ApprovedSubKey, ""), ex);
            return null;
        }
    }

    /// <summary>
    ///     Reads the StartupApproved switch. The value is a 12-byte blob whose first byte carries the
    ///     state: bit 0 set means disabled. A missing value means the entry has never been switched
    ///     off, so it is enabled.
    /// </summary>
    private static bool ReadApprovedEnabled(RegistryKey? key, RunLocation location, string valueName)
    {
        if (location.ApprovedSubKey is null || key is null)
            return true;

        try
        {
            if (key.GetValue(valueName) is not byte[] { Length: > 0 } raw)
                return true;

            return (raw[0] & 1) == 0;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read StartupApproved state for {valueName}");
            // Unreadable reads as enabled, which can make a denied entry look switched on again,
            // so the tab must say so.
            StartupScanIssues.Report(ApprovedDisplayPath(location.Hive, location.ApprovedSubKey, valueName), ex);
            return true;
        }
    }

    /// <summary>Switches a Run entry on or off the same way Task Manager does.</summary>
    public static bool SetEnabled(string? handle, bool enabled, out string? error)
    {
        error = null;

        if (!TryParseHandle(handle, out var hive, out _, out var approvedSubKey, out var valueName))
        {
            error = "Entry cannot be switched.";
            return false;
        }

        try
        {
            // StartupApproved itself is not redirected, so always use the 64-bit view; which of the
            // Run / Run32 subkeys to write is already encoded in the handle.
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.CreateSubKey($@"{ApprovedRoot}\{approvedSubKey}", writable: true);
            if (key is null)
            {
                error = $"{ApprovedDisplayPath(hive, approvedSubKey, valueName)}: key is not writable.";
                return false;
            }

            var blob = new byte[12];
            if (enabled)
            {
                blob[0] = 2;
            }
            else
            {
                blob[0] = 3;
                // Bytes 4..11 hold the FILETIME of the change; Task Manager shows it as "disabled on".
                BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(blob, 4);
            }

            key.SetValue(valueName, blob, RegistryValueKind.Binary);
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to set StartupApproved state for {valueName}");
            error = $"{ApprovedDisplayPath(hive, approvedSubKey, valueName)}: {ErrorInfo.Describe(ex)}";
            return false;
        }
    }

    private static string ApprovedDisplayPath(RegistryHive hive, string approvedSubKey, string valueName) =>
        $@"{(hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU")}\{ApprovedRoot}\{approvedSubKey}\{valueName}";

    /// <summary>
    ///     The raw StartupApproved value behind a handle, for diagnostics: the full path and the
    ///     bytes (bit 0 of the first byte set means disabled), or why it could not be read.
    /// </summary>
    public static string DescribeApprovedValue(string? handle)
    {
        if (!TryParseHandle(handle, out var hive, out _, out var approvedSubKey, out var valueName))
            return $"(handle '{handle}' is not a StartupApproved handle)";

        var path = ApprovedDisplayPath(hive, approvedSubKey, valueName);
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey($@"{ApprovedRoot}\{approvedSubKey}");
            return key?.GetValue(valueName) switch
            {
                byte[] raw => $"{path} = {Convert.ToHexString(raw)}",
                null => $"{path} = (missing)",
                var other => $"{path} = {other} ({other.GetType().Name})",
            };
        }
        catch (Exception ex)
        {
            return $"{path}: {ErrorInfo.Describe(ex)}";
        }
    }

    /// <summary>Reads a Startup folder shortcut's StartupApproved switch.</summary>
    public static bool IsStartupFolderEnabled(bool perUser, string fileName)
    {
        var location = new RunLocation(
            perUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine,
            RegistryView.Registry64,
            "",
            "StartupFolder",
            false
        );
        using var baseKey = RegistryKey.OpenBaseKey(location.Hive, RegistryView.Registry64);
        using var approvedKey = TryOpenApprovedKey(baseKey, location);
        return ReadApprovedEnabled(approvedKey, location, fileName);
    }

    /// <summary>The handle <see cref="SetEnabled" /> expects for a Startup folder shortcut.</summary>
    public static string StartupFolderHandle(bool perUser, string fileName) =>
        $"{(perUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine)}|{RegistryView.Registry64}|StartupFolder|{fileName}";

    /// <summary>Reads the current command string of a Run or RunOnce registry value, if it still exists.</summary>
    public static bool TryReadValue(RegistryValueDeleteTarget target, out string command)
    {
        command = "";

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(target.Hive, target.View);
            using var key = baseKey.OpenSubKey(target.SubKey);
            if (key?.GetValue(target.ValueName) is string value && !string.IsNullOrWhiteSpace(value))
            {
                command = value;
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read startup registry value {target.ValueName}");
        }

        return false;
    }

    /// <summary>Deletes an orphaned Run or RunOnce registry value and its StartupApproved flag if present.</summary>
    public static bool Delete(RegistryValueDeleteTarget target, string expectedCommand, out string? error)
    {
        error = null;

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(target.Hive, target.View);
            using var key = baseKey.OpenSubKey(target.SubKey, writable: true);
            if (key is not null)
            {
                if (key.GetValue(target.ValueName) is { } current && !Equals(current, expectedCommand))
                {
                    error = Jeek.Avalonia.Localization.Localizer.Get("StartupRegistryCommandChanged");
                    return false;
                }
                key.DeleteValue(target.ValueName, throwOnMissingValue: false);
                if (key.GetValue(target.ValueName) is not null)
                {
                    error = "The registry value could not be deleted.";
                    return false;
                }
            }

            if (target.ApprovedSubKey is not null)
                DeleteApprovedValue(target.Hive, target.ApprovedSubKey, target.ValueName);

            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to delete startup registry value {target.ValueName}");
            error = ErrorInfo.Describe(ex);
            return false;
        }
    }

    internal static void DeleteApprovedValue(RegistryHive hive, string approvedSubKey, string valueName)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey($@"{ApprovedRoot}\{approvedSubKey}", writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to clean up StartupApproved value {valueName}");
        }
    }
}
