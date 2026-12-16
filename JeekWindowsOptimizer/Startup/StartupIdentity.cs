using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JeekWindowsOptimizer.Startup;

/// <summary>
///     Turns a startup entry into a key that is stable across machines and across the software's own
///     updates, because the decision ledger is keyed by it and keeps entries forever.
///     <para>
///         Two keys are produced. The strict key identifies the exact registration. The loose key
///         drops everything machine- and location-specific and is only consulted when the strict key
///         misses, so a decision made on one machine can still be offered on another where the
///         program sits somewhere else.
///     </para>
/// </summary>
public static partial class StartupIdentity
{
    /// <summary>Longest first: %LocalAppData% must win over %UserProfile%.</summary>
    private static readonly (string Token, string LowerPath, string LowerPrefix)[] PathTokens = BuildPathTokens();
    private static readonly Lock PathEnvLock = new();
    private static string? _cachedPathEnv;
    private static string[] _cachedPathDirs = [];
    private static readonly Lock PathExtLock = new();
    private static string? _cachedPathExtEnv;
    private static string[] _cachedPathExts = [];

    private static readonly string[] DefaultPathExtensions =
    [
        ".exe", ".com", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msc",
    ];

    private static readonly HashSet<string> ExecutableLikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".ps1", ".msc", ".scr", ".msi", ".dll", ".cpl", ".lnk", ".sys", ".hta", ".ocx",
    };

    private static readonly HashSet<string> CmdBuiltInCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "assoc", "break", "cd", "chdir", "cls", "color", "copy", "date", "del", "dir",
        "echo", "endlocal", "erase", "exit", "for", "ftype", "goto", "if", "md", "mkdir",
        "mklink", "move", "path", "pause", "popd", "prompt", "pushd", "rd", "rem", "ren",
        "rename", "rmdir", "set", "setlocal", "shift", "time", "timeout", "title", "type",
        "ver", "verify", "vol", "xcopy",
    };

    private static (string, string, string)[] BuildPathTokens()
    {
        var tokens = new List<(string Token, string LowerPath, string LowerPrefix)>();

        void Add(string token, string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                var lower = path.TrimEnd('\\').ToLowerInvariant();
                tokens.Add((token, lower, lower + "\\"));
            }
        }

        Add("%localappdata%", Folder(Environment.SpecialFolder.LocalApplicationData));
        Add("%appdata%", Folder(Environment.SpecialFolder.ApplicationData));
        Add("%commonprogramfiles(x86)%", Environment.GetEnvironmentVariable("CommonProgramFiles(x86)") ?? "");
        Add("%commonprogramfiles%", Environment.GetEnvironmentVariable("CommonProgramFiles") ?? "");
        Add("%programfiles(x86)%", Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "");
        Add("%programfiles%", Environment.GetEnvironmentVariable("ProgramW6432")
            ?? Environment.GetEnvironmentVariable("ProgramFiles") ?? "");
        Add("%programdata%", Folder(Environment.SpecialFolder.CommonApplicationData));
        Add("%systemroot%", Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows");
        Add("%userprofile%", Folder(Environment.SpecialFolder.UserProfile));
        Add("%systemdrive%", Environment.GetEnvironmentVariable("SystemDrive") ?? "C:");

        return [.. tokens.OrderByDescending(t => t.LowerPath.Length)];
    }

    private static string Folder(Environment.SpecialFolder folder)
    {
        try
        {
            return Environment.GetFolderPath(folder);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    ///     True only for regular Win32 drive (<c>C:\...</c>) or UNC (<c>\\server\share...</c>) paths.
    ///     Rejects device/volume GUID namespaces (<c>\\?\...</c>, <c>\\.\...</c>), NT object paths
    ///     (<c>\Device\...</c>, <c>\Global??\...</c>, <c>\??\...</c>), drive-relative paths
    ///     (<c>C:foo</c>), single-backslash paths (<c>\foo</c>) and bare names.
    /// </summary>
    internal static bool IsValidWin32Path(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;

        if (path.Length >= 3
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && path[2] is '\\' or '/')
            return Path.IsPathFullyQualified(path);

        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var rest = path.AsSpan(2);
            var slash = rest.IndexOfAny('\\', '/');
            if (slash <= 0 || slash == rest.Length - 1)
                return false;
            var afterServer = rest[(slash + 1)..];
            var nextSlash = afterServer.IndexOfAny('\\', '/');
            var shareLength = nextSlash < 0 ? afterServer.Length : nextSlash;
            return shareLength > 0 && Path.IsPathFullyQualified(path);
        }

        return false;
    }

    /// <summary>
    ///     True when the string is a URI scheme, shell protocol (e.g. <c>shell:AppsFolder\...</c>,
    ///     <c>ms-settings:...</c>, <c>https://...</c>, <c>javascript:...</c>) or a bare UWP AUMID
    ///     (<c>PackageFamilyName!AppId</c>), rather than a local filesystem path.
    /// </summary>
    internal static bool IsUriOrShellCommand(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim().Trim('"').Trim();
        if (text.Length == 0)
            return false;

        if (text.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            return true;

        var colon = text.IndexOf(':');
        if (colon > 1 && char.IsAsciiLetter(text[0]))
        {
            var isScheme = true;
            for (var i = 1; i < colon; i++)
            {
                var ch = text[i];
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('+' or '-' or '.'))
                {
                    isScheme = false;
                    break;
                }
            }
            if (isScheme)
                return true;
        }

        // Bare UWP Application User Model ID (e.g. Microsoft.WindowsTerminal_8wekyb3d8bbwe!App).
        if (!text.Contains('\\') && !text.Contains('/') && text.Contains('!'))
            return true;

        return false;
    }

    /// <summary>
    ///     True when the path still contains an unexpanded <c>%VAR%</c> environment variable reference.
    /// </summary>
    internal static bool HasUnexpandedEnvVariable(string value)
    {
        var i = 0;
        while (i < value.Length)
        {
            var open = value.IndexOf('%', i);
            if (open < 0 || open + 2 >= value.Length)
                return false;

            var close = value.IndexOf('%', open + 1);
            if (close < 0)
                return false;

            if (close > open + 1)
            {
                var span = value.AsSpan(open + 1, close - open - 1);
                if (span.IndexOfAny("\\/\r\n\t ") < 0)
                    return true;
            }

            i = close + 1;
        }

        return false;
    }

    private static bool IsWindowsAppsPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = path.Replace('/', '\\');
        var programFiles = Environment.GetEnvironmentVariable("ProgramW6432")
            ?? Environment.GetEnvironmentVariable("ProgramFiles")
            ?? @"C:\Program Files";
        var windowsAppsPrefix = programFiles.TrimEnd('\\') + @"\WindowsApps\";
        if (normalized.StartsWith(windowsAppsPrefix, StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized.Length >= 3
            && char.IsAsciiLetter(normalized[0])
            && normalized[1] == ':'
            && normalized.AsSpan(2).StartsWith(@"\Program Files\WindowsApps\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSystemRelativePath(string value)
    {
        if (value.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("system32/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(@"syswow64\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("syswow64/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(@"sysnative\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("sysnative/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(@"drivers\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("drivers/", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(@"system\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("system/", StringComparison.OrdinalIgnoreCase))
            return true;

        // Kernel/FS drivers can register paths relative to %SystemRoot% (e.g. system32\drivers\foo.sys).
        return value.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Only a confirmed missing local target on a ready, reachable local volume is an orphan.</summary>
    internal static bool IsMissingTarget(string path)
    {
        if (!IsValidWin32Path(path))
            return false;

        // Conservative: never classify UNC/network shares, URIs, unexpanded env vars, or Store
        // WindowsApps packages as missing local files.
        if (path.StartsWith(@"\\", StringComparison.Ordinal)
            || IsUriOrShellCommand(path)
            || HasUnexpandedEnvVariable(path)
            || IsWindowsAppsPath(path))
            return false;

        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (TryResolveWithPathExt(path, out _))
                return false;

            if (ExistsInSysWow64Fallback(path))
                return false;

            return IsReadyLocalVolume(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool ExistsInSysWow64Fallback(string path)
    {
        try
        {
            var systemRoot = (Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows").TrimEnd('\\');
            var sys32Prefix = systemRoot + @"\System32\";
            if (!path.StartsWith(sys32Prefix, StringComparison.OrdinalIgnoreCase))
                return false;

            var wow64Candidate = systemRoot + @"\SysWOW64\" + path[sys32Prefix.Length..];
            return File.Exists(wow64Candidate) || TryResolveWithPathExt(wow64Candidate, out _);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReadyLocalVolume(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                return false;

            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network)
                return false;

            return drive.IsReady;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Resolves native paths, environment variables, driver paths and bare executable names.</summary>
    public static string ExpandPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var value = path.Trim().Trim('"').Trim();
        if (value.Length == 0)
            return "";

        if (IsUriOrShellCommand(value))
            return value;

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

        try
        {
            value = Environment.ExpandEnvironmentVariables(value);
        }
        catch
        {
            // Keep the raw text if expansion fails.
        }

        if (IsUriOrShellCommand(value))
            return value;

        // Native object paths and extended-length Win32 prefixes from service/driver ImagePath values.
        if (TryStripWin32NamespacePrefix(value, out var stripped))
        {
            value = stripped;
        }
        else if (value.StartsWith(@"\??\", StringComparison.Ordinal)
            || value.StartsWith(@"\\?\", StringComparison.Ordinal)
            || value.StartsWith(@"\\.\", StringComparison.Ordinal)
            || value.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith(@"\Global??\", StringComparison.OrdinalIgnoreCase))
        {
            // Non-regular NT object, device, or volume GUID path (e.g. \Device\..., \Global??\...,
            // \??\Volume{...}, \\?\Volume{...}). Keep verbatim so it is neither combined with
            // SystemRoot nor resolved against the process's current working drive.
            return value;
        }
        else if (value.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            value = Path.Combine(systemRoot, value[12..]);
        }

        if (!Path.IsPathRooted(value) && value.Length > 0)
        {
            if (HasUnexpandedEnvPrefix(value) || HasUnexpandedEnvVariable(value))
                return value;

            if (value.Contains('\\') || value.Contains('/'))
            {
                // Only well-known Windows system/driver relative paths resolve against %SystemRoot%.
                // Arbitrary relative paths depend on an unknown working directory and must stay verbatim.
                if (IsSystemRelativePath(value))
                    value = Path.Combine(systemRoot, value);
                else
                    return value;
            }
            else
            {
                // A bare name is what the shell would look up, not a file in the Windows folder.
                // Resolving it against SystemRoot invented a path that does not exist, which made
                // every such entry look orphaned.
                value = ResolveBareName(value, systemRoot);
            }
        }

        // An unresolved bare name, a single-backslash path (\foo\bar), or a drive-relative path
        // (C:foo) must stay untouched. Running it through GetFullPath would attach this process's
        // working directory or drive letter and invent a fake path that looks missing.
        if (!IsValidWin32Path(value))
            return value;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(value);
        }
        catch
        {
            return value;
        }

        if (!HasUnexpandedEnvVariable(fullPath)
            && !File.Exists(fullPath)
            && !Directory.Exists(fullPath)
            && TryResolveWithPathExt(fullPath, out var resolvedWithExt))
            return resolvedWithExt;

        return fullPath;
    }

    private static bool TryStripWin32NamespacePrefix(string value, out string stripped)
    {
        if (value.StartsWith(@"\??\", StringComparison.Ordinal)
            || value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            var rest = value[4..];
            if (rest.Length >= 3
                && char.IsAsciiLetter(rest[0])
                && rest[1] == ':'
                && rest[2] is '\\' or '/')
            {
                stripped = rest;
                return true;
            }

            if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase) && rest.Length > 4)
            {
                stripped = @"\\" + rest[4..];
                return true;
            }
        }

        stripped = "";
        return false;
    }

    private static bool HasUnexpandedEnvPrefix(string value)
    {
        if (value.Length < 3 || value[0] != '%')
            return false;
        var sep = value.IndexOfAny(['\\', '/']);
        var close = value.IndexOf('%', 1);
        return close > 1 && (sep < 0 || close < sep);
    }

    /// <summary>Looks a bare executable name up the way the shell would: System32, SystemRoot, SysWOW64, PATH, then App Paths.</summary>
    private static string ResolveBareName(string name, string systemRoot)
    {
        if (IsUriOrShellCommand(name))
            return name;

        var hasExtension = Path.GetExtension(name).Length > 0;
        var pathExts = hasExtension ? [] : GetPathExtensions();

        static string? TryDirectory(string dir, string name, string[] pathExts)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir))
                    return null;

                var expandedDir = Environment.ExpandEnvironmentVariables(dir);
                var candidate = Path.Combine(expandedDir, name);
                if (File.Exists(candidate))
                    return candidate;

                foreach (var ext in pathExts)
                {
                    var extCandidate = candidate + ext;
                    if (File.Exists(extCandidate))
                        return extCandidate;
                }
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
            return null;
        }

        if (TryDirectory(Path.Combine(systemRoot, "System32"), name, pathExts) is { } inSystem32)
            return inSystem32;

        if (TryDirectory(systemRoot, name, pathExts) is { } inSystemRoot)
            return inSystemRoot;

        if (TryDirectory(Path.Combine(systemRoot, "SysWOW64"), name, pathExts) is { } inSysWow64)
            return inSysWow64;

        foreach (var dir in GetPathDirectories())
        {
            if (TryDirectory(dir, name, pathExts) is { } found)
                return found;
        }

        if (TryResolveAppPath(name, hasExtension) is { } appPath)
            return appPath;

        return name;
    }

    private static string? TryResolveAppPath(string name, bool hasExtension)
    {
        const string appPathsRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
        var candidates = hasExtension ? new[] { name } : new[] { name + ".exe", name };
        RegistryHive[] hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];

        foreach (var hive in hives)
        {
            foreach (var candidate in candidates)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                    using var key = baseKey.OpenSubKey($@"{appPathsRoot}\{candidate}");
                    if (key?.GetValue("") is not string raw || string.IsNullOrWhiteSpace(raw))
                        continue;

                    var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"').Trim());
                    if (expanded.Length > 0 && File.Exists(expanded))
                        return expanded;
                }
                catch
                {
                    // Ignore inaccessible App Paths entries.
                }
            }
        }

        return null;
    }

    private static bool TryResolveWithPathExt(string path, out string resolved)
    {
        resolved = "";
        if (!IsValidWin32Path(path))
            return false;

        var existingExt = Path.GetExtension(path);
        if (existingExt.Length > 0 && ExecutableLikeExtensions.Contains(existingExt))
            return false;

        foreach (var ext in GetPathExtensions())
        {
            try
            {
                var candidate = path + ext;
                if (File.Exists(candidate))
                {
                    resolved = candidate;
                    return true;
                }
            }
            catch
            {
                // Ignore invalid paths.
            }
        }

        return false;
    }

    private static string[] GetPathExtensions()
    {
        var raw = Environment.GetEnvironmentVariable("PATHEXT") ?? "";
        lock (PathExtLock)
        {
            if (string.Equals(_cachedPathExtEnv, raw, StringComparison.Ordinal) && _cachedPathExts.Length > 0)
                return _cachedPathExts;

            _cachedPathExtEnv = raw;
            var parsed = raw
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(e => e.Length > 1 && e[0] == '.')
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (parsed.Count == 0)
            {
                _cachedPathExts = DefaultPathExtensions;
                return _cachedPathExts;
            }

            // Ensure .exe is checked first because it is by far the most common startup target.
            var exeIndex = parsed.FindIndex(e => e.Equals(".exe", StringComparison.OrdinalIgnoreCase));
            if (exeIndex > 0)
            {
                parsed.RemoveAt(exeIndex);
                parsed.Insert(0, ".exe");
            }
            else if (exeIndex < 0)
            {
                parsed.Insert(0, ".exe");
            }

            _cachedPathExts = [.. parsed];
            return _cachedPathExts;
        }
    }

    private static string[] GetPathDirectories()
    {
        var raw = Environment.GetEnvironmentVariable("PATH") ?? "";
        lock (PathEnvLock)
        {
            if (string.Equals(_cachedPathEnv, raw, StringComparison.Ordinal))
                return _cachedPathDirs;

            _cachedPathEnv = raw;
            _cachedPathDirs = raw
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(d => d.Trim('"'))
                .Where(d => d.Length > 0)
                .ToArray();
            return _cachedPathDirs;
        }
    }

    /// <summary>
    ///     Rewrites a path into a machine-independent form: known folders become tokens, and path
    ///     segments that are only a version number, a GUID or a hash become placeholders, so an
    ///     update that moves a program from <c>app\1.2.3\app.exe</c> to <c>app\1.2.4\app.exe</c>
    ///     does not read as a brand new entry needing confirmation.
    /// </summary>
    public static string NormalizePath(string? path)
    {
        var value = ExpandPath(path);
        if (value.Length == 0)
            return "";

        value = value.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();

        foreach (var (token, lower, lowerPrefix) in PathTokens)
        {
            if (value.Equals(lower, StringComparison.Ordinal))
                return token;
            if (value.StartsWith(lowerPrefix, StringComparison.Ordinal))
            {
                value = token + value[lower.Length..];
                break;
            }
        }

        return CollapseVolatileSegments(value);
    }

    private static string CollapseVolatileSegments(string path)
    {
        var segments = path.Split('\\');
        for (var i = 0; i < segments.Length; i++)
        {
            // Never touch the final segment: that is the file name and it identifies the program.
            if (i == segments.Length - 1)
                break;

            var segment = segments[i];
            if (segment.Length == 0 || segment.StartsWith('%'))
                continue;

            if (GuidSegment().IsMatch(segment))
                segments[i] = "#guid";
            else if (VersionSegment().IsMatch(segment))
                segments[i] = "#ver";
            else if (HashSegment().IsMatch(segment))
                segments[i] = "#hash";
        }

        return string.Join('\\', segments);
    }

    [GeneratedRegex(@"^\{?[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\}?$", RegexOptions.IgnoreCase)]
    private static partial Regex GuidSegment();

    [GeneratedRegex(@"^v?\d+(\.\d+)+([-_+.][0-9a-z]+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionSegment();

    [GeneratedRegex(@"^[0-9a-f]{16,}$", RegexOptions.IgnoreCase)]
    private static partial Regex HashSegment();

    /// <summary>
    ///     Best-effort extraction of the executable a command line runs. Handles quoting, and steps
    ///     through the usual launchers so the entry is attributed to the DLL or script that actually
    ///     does the work rather than to rundll32 or cmd.
    /// </summary>
    public static string ExtractImagePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return "";

        var (head, rest) = SplitFirstArgument(commandLine.Trim());
        if (head.Length == 0)
            return "";

        var fileName = Path.GetFileName(head).ToLowerInvariant();

        switch (fileName)
        {
            case "rundll32.exe":
            case "rundll32":
            {
                // rundll32 [switches] <dll>,<entry point>. The switches matter: "/d" in front of
                // the DLL is common in Windows' own tasks, and taking it as the target produced a
                // nonsense path.
                var afterSwitches = SkipSwitches(rest);
                var target = ExtractRundll32Target(afterSwitches);
                return Sane(target) && !IsUriOrShellCommand(target) ? target : head;
            }
            case "cmd.exe":
            case "cmd":
            {
                // "cmd /c start /b FanControl.exe" is FanControl, not cmd. Without this every
                // cmd-launched entry would share one identity, and a decision recorded for one
                // could be offered for another.
                var inner = SkipSwitches(rest);
                if (inner.StartsWith("start", StringComparison.OrdinalIgnoreCase)
                    && (inner.Length == 5 || char.IsWhiteSpace(inner[5])))
                {
                    inner = SkipSwitches(inner[5..]);
                    // "start" treats a leading quoted argument as the window title whenever another
                    // command follows it (e.g. `cmd /c start "" "C:\App\app.exe"`).
                    if (inner.StartsWith('"'))
                    {
                        var (_, afterTitle) = SplitFirstArgument(inner);
                        if (!string.IsNullOrWhiteSpace(afterTitle))
                            inner = SkipSwitches(afterTitle);
                    }
                }
                else if (inner.StartsWith("call", StringComparison.OrdinalIgnoreCase)
                    && (inner.Length == 4 || char.IsWhiteSpace(inner[4])))
                {
                    inner = inner[4..].TrimStart();
                }

                var (firstToken, _) = SplitFirstArgument(inner);
                if (firstToken.Length == 0
                    || CmdBuiltInCommands.Contains(firstToken)
                    || IsUriOrShellCommand(firstToken))
                    return head;

                var target = ExtractImagePath(inner);
                return Sane(target) && !IsUriOrShellCommand(target) ? target : head;
            }
            case "regsvr32.exe":
            case "regsvr32":
            case "mshta.exe":
            case "mshta":
            case "wscript.exe":
            case "wscript":
            case "cscript.exe":
            case "cscript":
            {
                var (target, _) = SplitFirstArgument(SkipSwitches(rest));
                return Sane(target) && !IsUriOrShellCommand(target) ? target : head;
            }
            case "powershell.exe":
            case "powershell":
            case "pwsh.exe":
            case "pwsh":
                return ExtractPowerShellTarget(head, rest);
            default:
                return head;
        }
    }

    private static string ExtractRundll32Target(string afterSwitches)
    {
        if (afterSwitches.Length == 0)
            return "";

        // Handle unquoted paths with spaces before the entry-point comma, e.g.
        // `rundll32.exe C:\Program Files\Vendor\helper.dll,EntryPoint`.
        if (afterSwitches[0] != '"')
        {
            var commaIndex = afterSwitches.IndexOf(',');
            if (commaIndex > 0)
            {
                var beforeComma = afterSwitches[..commaIndex].Trim();
                if (beforeComma.Contains(' ')
                    && (LooksLikeExistingFile(beforeComma) || HasExecutableLikeExtension(beforeComma)))
                    return beforeComma;
            }
        }

        var (target, _) = SplitFirstArgument(afterSwitches);
        var comma = target.IndexOf(',');
        if (comma >= 0)
            target = target[..comma];
        return target;
    }

    private static string ExtractPowerShellTarget(string head, string arguments)
    {
        var remaining = arguments.TrimStart();
        while (remaining.StartsWith('-') || remaining.StartsWith('/'))
        {
            var (flag, afterFlag) = SplitFirstArgument(remaining);
            if (afterFlag.Length == remaining.Length)
                break;

            var trimmedFlag = flag.TrimStart('-', '/');
            var colon = trimmedFlag.IndexOf(':');
            var name = (colon >= 0 ? trimmedFlag[..colon] : trimmedFlag).ToLowerInvariant();
            var inlineValue = colon >= 0 ? trimmedFlag[(colon + 1)..].Trim('"') : null;

            if (name is "c" or "command" or "e" or "ec" or "encodedcommand")
                return head;

            if (name is "f" or "file")
            {
                if (!string.IsNullOrWhiteSpace(inlineValue))
                    return Sane(inlineValue) && !IsUriOrShellCommand(inlineValue) ? inlineValue : head;

                var (script, _) = SplitFirstArgument(afterFlag);
                return Sane(script) && !IsUriOrShellCommand(script) ? script : head;
            }

            remaining = afterFlag.TrimStart();
            if (
                inlineValue is null
                && name
                is "ep"
                    or "executionpolicy"
                    or "w"
                    or "windowstyle"
                    or "if"
                    or "inputformat"
                    or "of"
                    or "outputformat"
                    or "v"
                    or "version"
                    or "wd"
                    or "workingdirectory"
                    or "configurationname"
                    or "custompipename"
                    or "settingsfile"
            )
            {
                var (_, afterValue) = SplitFirstArgument(remaining);
                remaining = afterValue.TrimStart();
            }
        }

        var (target, _) = SplitFirstArgument(remaining);
        return Sane(target) && !IsUriOrShellCommand(target) ? target : head;
    }

    /// <summary>
    ///     Rejects a "target" that is really a leftover switch or an empty string. Attributing an
    ///     entry to something like <c>/d</c> would put nonsense in its permanent ledger key.
    /// </summary>
    private static bool Sane(string target) =>
        target.Length > 0 && !target.StartsWith('/') && !target.StartsWith('-');

    private static string SkipSwitches(string arguments)
    {
        var remaining = arguments.TrimStart();
        while (remaining.StartsWith('-') || remaining.StartsWith('/'))
        {
            var (_, rest) = SplitFirstArgument(remaining);
            if (rest.Length == remaining.Length)
                break;
            remaining = rest.TrimStart();
        }

        return remaining;
    }

    /// <summary>Splits a Windows command line into its executable/file part and remaining arguments.</summary>
    public static (string FileName, string Arguments) SplitCommandLine(string? commandLine) =>
        string.IsNullOrWhiteSpace(commandLine) ? ("", "") : SplitFirstArgument(commandLine);

    private static (string Head, string Remainder) SplitFirstArgument(string value)
    {
        var text = value.TrimStart();
        if (text.Length == 0)
            return ("", "");

        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end < 0 ? (text[1..], "") : (text[1..end], text[(end + 1)..].TrimStart());
        }

        // An unquoted path with spaces and no arguments is the whole string. The prefix walk below
        // only ever tests text up to a space, so without this a command such as
        // C:\Program Files\Npcap\CheckStatus.bat would be cut down to C:\Program.
        if (LooksLikeExistingFile(text))
            return (text, "");

        // Unquoted paths with spaces are common ("C:\Program Files\App\app.exe -run"). Extend the
        // candidate across spaces while a longer prefix still names an existing file.
        var space = text.IndexOf(' ');
        if (space < 0)
            return (text, "");

        string? existingCandidate = null;
        var probe = space;
        while (probe >= 0)
        {
            var prefix = text[..probe];
            if (LooksLikeExistingFile(prefix))
                existingCandidate = prefix;
            probe = text.IndexOf(' ', probe + 1);
        }

        if (existingCandidate is not null)
            return (existingCandidate, text[existingCandidate.Length..].TrimStart());

        // When an unquoted path with spaces points to a missing file (e.g.
        // `C:\Program Files\Old App\app.exe --silent`), recover the full executable path instead
        // of truncating at the first space (`C:\Program`). Only apply to strings that start like
        // a filesystem path (never switches like `/c` or `-NoProfile`) and stop before any quote.
        if (StartsLikeFileSystemPath(text))
        {
            var quotePos = text.IndexOf('"');
            var limit = quotePos >= 0 ? quotePos : text.Length;
            var extProbe = space;
            while (extProbe >= 0 && extProbe <= limit)
            {
                var prefix = text[..extProbe];
                if (HasExecutableLikeExtension(prefix))
                    return (prefix, text[prefix.Length..].TrimStart());
                extProbe = text.IndexOf(' ', extProbe + 1);
            }

            if (quotePos < 0 && HasExecutableLikeExtension(text))
                return (text, "");
        }

        var fallback = text[..space];
        return (fallback, text[fallback.Length..].TrimStart());
    }

    private static bool StartsLikeFileSystemPath(string text)
    {
        if (text.Length < 3 || text[0] is '-' or '/')
            return false;

        if (char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/')
            return true;

        if (text.StartsWith(@"\\", StringComparison.Ordinal)
            || text.StartsWith(@"\??\", StringComparison.Ordinal)
            || text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return true;

        if (text[0] == '%')
        {
            var close = text.IndexOf('%', 1);
            if (close > 1 && close + 1 < text.Length && text[close + 1] is '\\' or '/')
                return true;
        }

        return false;
    }

    private static bool HasExecutableLikeExtension(string candidate)
    {
        try
        {
            var ext = Path.GetExtension(candidate.Trim('"'));
            return ext.Length > 0 && ExecutableLikeExtensions.Contains(ext);
        }
        catch
        {
            return false;
        }
    }

    private static bool LooksLikeExistingFile(string candidate)
    {
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(candidate.Trim('"'));
            if (expanded.Length == 0)
                return false;

            if (File.Exists(expanded))
                return true;

            return TryResolveWithPathExt(expanded, out _);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     The strict key: kind, registration location, entry name and normalized image path. Any of
    ///     those changing is a different entry that must be confirmed again, which is the point:
    ///     a new binary taking over an existing Run value should not inherit its permission.
    /// </summary>
    public static string ComputeKey(
        StartupItemKind kind,
        string location,
        string name,
        string? imagePath
    )
    {
        var builder = new StringBuilder();
        builder.Append(kind).Append('|');
        builder.Append(location.ToLowerInvariant()).Append('|');
        builder.Append(name.ToLowerInvariant()).Append('|');
        builder.Append(NormalizePath(imagePath));
        return builder.ToString();
    }

    /// <summary>
    ///     The loose key: kind, file name and publisher only. Used as a fallback so a decision made
    ///     on another machine still matches when the program is installed elsewhere. A loose match
    ///     is surfaced to the user rather than applied silently.
    /// </summary>
    public static string ComputeLooseKey(
        StartupItemKind kind,
        string? entryName,
        string? imagePath,
        string? publisher
    )
    {
        // The entry name stays in. Without it, two registrations of one executable, such as the
        // gupdate and gupdatem services that both run GoogleUpdate.exe, share a loose key, and a
        // decision about one gets applied to its sibling. What legitimately differs between
        // machines is where the program is installed, not what its registration is called.
        if (string.IsNullOrWhiteSpace(entryName))
            return "";

        var fileName = "";
        try
        {
            var normalized = NormalizePath(imagePath);
            fileName = Path.GetFileName(normalized);
        }
        catch
        {
            // Leave empty; the loose key is then too weak to match and simply never hits.
        }

        if (fileName.Length == 0)
            return "";

        return $"~|{kind}|{entryName.Trim().ToLowerInvariant()}|{fileName}|{(publisher ?? "").ToLowerInvariant()}";
    }
}
