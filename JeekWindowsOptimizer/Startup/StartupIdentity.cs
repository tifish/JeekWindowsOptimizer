using System.Text;
using System.Text.RegularExpressions;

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

    /// <summary>Only a confirmed missing target on a reachable volume is an orphan.</summary>
    internal static bool IsMissingTarget(string path)
    {
        if (!IsValidWin32Path(path))
            return false;
        try
        {
            File.GetAttributes(path);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Directory.Exists(Path.GetPathRoot(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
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

        var systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";

        try
        {
            value = Environment.ExpandEnvironmentVariables(value);
        }
        catch
        {
            // Keep the raw text if expansion fails.
        }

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
            if (HasUnexpandedEnvPrefix(value))
                return value;

            value = value.Contains('\\') || value.Contains('/')
                // Driver ImagePath values are relative to the Windows directory.
                ? Path.Combine(systemRoot, value)
                // A bare name is what the shell would look up, not a file in the Windows folder.
                // Resolving it against SystemRoot invented a path that does not exist, which made
                // every such entry look orphaned.
                : ResolveBareName(value, systemRoot);
        }

        // An unresolved bare name, a single-backslash path (\foo\bar), or a drive-relative path
        // (C:foo) must stay untouched. Running it through GetFullPath would attach this process's
        // working directory or drive letter and invent a fake path that looks missing.
        if (!IsValidWin32Path(value))
            return value;

        try
        {
            return Path.GetFullPath(value);
        }
        catch
        {
            return value;
        }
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

    /// <summary>Looks a bare executable name up the way the shell would: System32, then PATH.</summary>
    private static string ResolveBareName(string name, string systemRoot)
    {
        var hasExtension = Path.GetExtension(name).Length > 0;
        var exeName = hasExtension ? null : name + ".exe";

        static string? TryDirectory(string dir, string name, string? exeName)
        {
            try
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
                if (exeName is not null)
                {
                    var exeCandidate = Path.Combine(dir, exeName);
                    if (File.Exists(exeCandidate))
                        return exeCandidate;
                }
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
            return null;
        }

        if (TryDirectory(Path.Combine(systemRoot, "System32"), name, exeName) is { } inSystem32)
            return inSystem32;

        foreach (var dir in GetPathDirectories())
        {
            if (TryDirectory(dir, name, exeName) is { } found)
                return found;
        }

        return name;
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
                var (target, _) = SplitFirstArgument(SkipSwitches(rest));
                var comma = target.IndexOf(',');
                if (comma >= 0)
                    target = target[..comma];
                return Sane(target) ? target : head;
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
                    inner = SkipSwitches(inner[5..]);

                var target = ExtractImagePath(inner);
                return Sane(target) ? target : head;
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
                return Sane(target) ? target : head;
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

    private static string ExtractPowerShellTarget(string head, string arguments)
    {
        var remaining = arguments.TrimStart();
        while (remaining.StartsWith('-') || remaining.StartsWith('/'))
        {
            var (flag, afterFlag) = SplitFirstArgument(remaining);
            if (afterFlag.Length == remaining.Length)
                break;

            var name = flag.TrimStart('-', '/').ToLowerInvariant();
            if (name is "c" or "command" or "e" or "ec" or "encodedcommand")
                return head;

            if (name is "f" or "file")
            {
                var (script, _) = SplitFirstArgument(afterFlag);
                return Sane(script) ? script : head;
            }

            remaining = afterFlag.TrimStart();
            if (
                name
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
        return Sane(target) ? target : head;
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

        var candidate = text[..space];
        var probe = space;
        while (probe >= 0)
        {
            var expanded = text[..probe];
            if (LooksLikeExistingFile(expanded))
                candidate = expanded;
            probe = text.IndexOf(' ', probe + 1);
        }

        return (candidate, text[candidate.Length..].TrimStart());
    }

    private static bool LooksLikeExistingFile(string candidate)
    {
        try
        {
            var expanded = Environment.ExpandEnvironmentVariables(candidate.Trim('"'));
            return expanded.Length > 0 && File.Exists(expanded);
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
