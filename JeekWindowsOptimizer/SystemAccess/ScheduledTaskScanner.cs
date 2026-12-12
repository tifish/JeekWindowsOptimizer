using System.Globalization;
using System.Xml.Linq;
using JeekTools;
using JeekWindowsOptimizer.Startup;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Walks the Task Scheduler tree and reports the tasks that run at logon or boot.
///     <para>
///         Only startup-shaped triggers are listed. A task that runs every Tuesday afternoon is a
///         scheduled job, not a startup item, and pulling all several hundred of them in would bury
///         the entries this tab exists to show.
///     </para>
/// </summary>
public static class ScheduledTaskScanner
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(ScheduledTaskScanner));

    public static List<RawStartupEntry> Scan()
    {
        var entries = new List<RawStartupEntry>();

        try
        {
            using var scope = WindowsScheduledTask.CreateConnectedService();
            var rootHr = scope.Service.GetFolder("\\", out var root);
            if (rootHr < 0 || root is null)
            {
                StartupScanIssues.Report(@"Task Scheduler \", $"GetFolder 0x{rootHr:X8}");
                return entries;
            }

            WalkFolder(root, entries, depth: 0);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate scheduled tasks");
            StartupScanIssues.Report("Task Scheduler", ex);
        }

        return entries;
    }

    internal static RawStartupEntry? ScanSingle(string taskPath)
    {
        if (string.IsNullOrWhiteSpace(taskPath))
            return null;

        try
        {
            using var scope = WindowsScheduledTask.CreateConnectedService();
            return WindowsScheduledTask.TryGetTask(scope.Service, taskPath, out var task) && task is not null
                ? ReadTask(task)
                : null;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read scheduled task {taskPath}");
            StartupScanIssues.Report($"Task Scheduler {taskPath}", ex);
            return null;
        }
    }

    private static void WalkFolder(
        WindowsScheduledTask.ITaskFolder folder,
        List<RawStartupEntry> entries,
        int depth
    )
    {
        // The tree is shallow in practice; the cap is only a guard against a pathological loop.
        if (depth > 12)
            return;

        try
        {
            // GetTasks(1) includes tasks that are hidden from the Task Scheduler UI. Persistence
            // very often sets the hidden flag, so leaving them out would defeat the purpose.
            if (folder.GetTasks(1, out var tasks) >= 0 && tasks is not null && tasks.get_Count(out var count) >= 0)
            {
                for (var i = 1; i <= count; i++)
                {
                    if (tasks.get_Item(WindowsScheduledTask.RawVariant.FromInt32(i), out var task) < 0 || task is null)
                        continue;

                    if (ReadTask(task) is { } entry)
                        entries.Add(entry);
                }
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read tasks in a scheduled task folder");
            StartupScanIssues.Report($"Task Scheduler {FolderPath(folder)}", ex);
        }

        try
        {
            if (folder.GetFolders(0, out var folders) < 0 || folders is null || folders.get_Count(out var count) < 0)
                return;

            for (var i = 1; i <= count; i++)
            {
                if (folders.get_Item(WindowsScheduledTask.RawVariant.FromInt32(i), out var child) < 0 || child is null)
                    continue;

                WalkFolder(child, entries, depth + 1);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to enumerate scheduled task subfolders");
            StartupScanIssues.Report($"Task Scheduler {FolderPath(folder)}", ex);
        }
    }

    private static RawStartupEntry? ReadTask(WindowsScheduledTask.IRegisteredTask task)
    {
        var path = "";

        try
        {
            if (task.get_Path(out var rawPath) < 0 || string.IsNullOrEmpty(rawPath))
                return null;
            path = rawPath;

            var enabled = task.get_Enabled(out var rawEnabled) >= 0 && rawEnabled != 0;
            if (task.get_Xml(out var xml) < 0 || string.IsNullOrWhiteSpace(xml))
                return null;

            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root is null)
                return null;

            var (hasStartupTrigger, triggers) = ReadTriggers(root);
            if (!hasStartupTrigger)
                return null;

            var (command, imagePath) = ReadPrimaryAction(root);
            var canModify = WindowsScheduledTask.CanModifyFromXml(xml);

            return new RawStartupEntry
            {
                Kind = StartupItemKind.ScheduledTask,
                Name = path,
                Location = "Task Scheduler",
                Command = command,
                ImagePath = imagePath,
                IsEnabled = enabled,
                CanToggle = canModify,
                ReadOnlyReasonKey = canModify ? null : "StartupStatusTaskProtected",
                RestoreState = path,
                DeleteTarget = canModify ? new ScheduledTaskDeleteTarget(path) : null,
                TaskTriggers = triggers,
            };
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read scheduled task {path}");
            StartupScanIssues.Report($"Task Scheduler {path}", ex);
            return null;
        }
    }

    private static string FolderPath(WindowsScheduledTask.ITaskFolder folder)
    {
        try
        {
            return folder.get_Path(out var path) >= 0 && !string.IsNullOrEmpty(path) ? path : "?";
        }
        catch
        {
            return "?";
        }
    }

    /// <summary>
    ///     Combines a relative program name with the task's working directory, which is the only
    ///     place that says where a bare name such as <c>FanControl.exe</c> actually lives.
    /// </summary>
    private static string ResolveAgainstWorkingDirectory(string image, string workingDirectory)
    {
        try
        {
            if (image.Length == 0 || workingDirectory.Length == 0)
                return image;

            var expandedImage = Environment.ExpandEnvironmentVariables(image.Trim('"'));
            if (Path.IsPathRooted(expandedImage))
                return image;

            var expandedDirectory = Environment.ExpandEnvironmentVariables(workingDirectory.Trim('"'));
            var combined = Path.Combine(expandedDirectory, expandedImage);
            return File.Exists(combined) ? combined : image;
        }
        catch
        {
            return image;
        }
    }

    private static (bool HasStartupTrigger, List<ScheduledTaskTriggerInfo> Triggers) ReadTriggers(
        XElement taskRoot
    )
    {
        var result = new List<ScheduledTaskTriggerInfo>();
        var hasStartup = false;
        var triggersElem = ElementLocal(taskRoot, "Triggers");
        if (triggersElem is null)
            return (false, result);

        foreach (var triggerElem in triggersElem.Elements())
        {
            try
            {
                var info = ParseTriggerElement(triggerElem);
                if (info.Kind is ScheduledTaskTriggerKind.Registration
                    or ScheduledTaskTriggerKind.Boot
                    or ScheduledTaskTriggerKind.Logon
                    or ScheduledTaskTriggerKind.SessionStateChange)
                {
                    hasStartup = true;
                }

                result.Add(info);
            }
            catch
            {
                // One unreadable trigger must not discard the rest.
            }
        }

        return (hasStartup, result);
    }

    private static ScheduledTaskTriggerInfo ParseTriggerElement(XElement triggerElem)
    {
        var localName = triggerElem.Name.LocalName;
        var kind = ScheduledTaskTriggerKind.Unknown;
        var interval = 0;

        switch (localName)
        {
            case "EventTrigger":
                kind = ScheduledTaskTriggerKind.Event;
                break;
            case "TimeTrigger":
                kind = ScheduledTaskTriggerKind.Time;
                break;
            case "CalendarTrigger":
                if (ElementLocal(triggerElem, "ScheduleByDay") is { } byDay)
                {
                    kind = ScheduledTaskTriggerKind.Daily;
                    interval = ParseInt(ElementValue(byDay, "DaysInterval"));
                }
                else if (ElementLocal(triggerElem, "ScheduleByWeek") is { } byWeek)
                {
                    kind = ScheduledTaskTriggerKind.Weekly;
                    interval = ParseInt(ElementValue(byWeek, "WeeksInterval"));
                }
                else if (ElementLocal(triggerElem, "ScheduleByMonth") is not null)
                {
                    kind = ScheduledTaskTriggerKind.Monthly;
                }
                else if (ElementLocal(triggerElem, "ScheduleByMonthDayOfWeek") is not null)
                {
                    kind = ScheduledTaskTriggerKind.MonthlyDayOfWeek;
                }
                break;
            case "IdleTrigger":
                kind = ScheduledTaskTriggerKind.Idle;
                break;
            case "RegistrationTrigger":
                kind = ScheduledTaskTriggerKind.Registration;
                break;
            case "BootTrigger":
                kind = ScheduledTaskTriggerKind.Boot;
                break;
            case "LogonTrigger":
                kind = ScheduledTaskTriggerKind.Logon;
                break;
            case "SessionStateChangeTrigger":
                kind = ScheduledTaskTriggerKind.SessionStateChange;
                break;
        }

        var enabledText = ElementValue(triggerElem, "Enabled");
        var enabled = enabledText is null || !string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase);

        var startBoundary = NormalizeOptional(ElementValue(triggerElem, "StartBoundary"));
        var delay = kind is ScheduledTaskTriggerKind.Event
            or ScheduledTaskTriggerKind.Registration
            or ScheduledTaskTriggerKind.Boot
            or ScheduledTaskTriggerKind.Logon
            or ScheduledTaskTriggerKind.SessionStateChange
            ? NormalizeOptional(ElementValue(triggerElem, "Delay"))
            : null;

        var userId = kind is ScheduledTaskTriggerKind.Logon or ScheduledTaskTriggerKind.SessionStateChange
            ? NormalizeOptional(ElementValue(triggerElem, "UserId"))
            : null;

        var sessionChange = ScheduledTaskSessionChange.Unknown;
        if (kind == ScheduledTaskTriggerKind.SessionStateChange)
        {
            sessionChange = ParseSessionStateChange(ElementValue(triggerElem, "StateChange"));
        }

        string? repeatInterval = null;
        if (ElementLocal(triggerElem, "Repetition") is { } repElem)
            repeatInterval = NormalizeOptional(ElementValue(repElem, "Interval"));

        return new ScheduledTaskTriggerInfo
        {
            Kind = kind,
            Enabled = enabled,
            SessionChange = sessionChange,
            UserId = userId,
            DelayIso = delay,
            StartBoundary = startBoundary,
            RepetitionIntervalIso = repeatInterval,
            Interval = interval,
        };
    }

    private static ScheduledTaskSessionChange ParseSessionStateChange(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ScheduledTaskSessionChange.Unknown;

        return value.Trim() switch
        {
            "ConsoleConnect" => ScheduledTaskSessionChange.ConsoleConnect,
            "ConsoleDisconnect" => ScheduledTaskSessionChange.ConsoleDisconnect,
            "RemoteConnect" => ScheduledTaskSessionChange.RemoteConnect,
            "RemoteDisconnect" => ScheduledTaskSessionChange.RemoteDisconnect,
            "SessionLock" => ScheduledTaskSessionChange.SessionLock,
            "SessionUnlock" => ScheduledTaskSessionChange.SessionUnlock,
            _ => ScheduledTaskSessionChange.Unknown,
        };
    }

    /// <summary>
    ///     The command and the file a task actually runs.
    ///     <para>
    ///         Most of Windows' own tasks run a COM handler rather than an executable. Reporting no
    ///         file for those makes them unattributable, so they cannot be recognised as Windows
    ///         components and they pile up in the list as "unsigned". Resolving the handler's class
    ///         id to its server gives them a real publisher.
    ///     </para>
    /// </summary>
    private static (string Command, string ImagePath) ReadPrimaryAction(XElement taskRoot)
    {
        var actionsElem = ElementLocal(taskRoot, "Actions");
        if (actionsElem is null)
            return ("", "");

        var actions = actionsElem.Elements().ToList();

        // An executable action is the more informative one, so prefer it over a handler.
        for (var pass = 0; pass < 2; pass++)
        {
            var wantedName = pass == 0 ? "Exec" : "ComHandler";

            foreach (var action in actions)
            {
                if (!string.Equals(action.Name.LocalName, wantedName, StringComparison.Ordinal))
                    continue;

                try
                {
                    if (pass == 0)
                    {
                        var path = (ElementValue(action, "Command") ?? "").Trim();
                        var arguments = (ElementValue(action, "Arguments") ?? "").Trim();
                        if (path.Length == 0)
                            continue;

                        var quotedPath = path.StartsWith('"') && path.EndsWith('"') && path.Length >= 2
                            ? path
                            : $"\"{path}\"";
                        var command = arguments.Length > 0 ? $"{quotedPath} {arguments}" : path;

                        // Run the whole command through the shared extractor rather than trusting
                        // the action's Command: a task that launches through cmd would otherwise be
                        // recorded as cmd, and every such task would share one identity.
                        var image = StartupIdentity.ExtractImagePath(command);
                        if (image.Length == 0)
                            image = path.Trim('"');

                        // A task can name its program relative to its own working directory.
                        var workingDirectory = ElementValue(action, "WorkingDirectory") ?? "";
                        image = ResolveAgainstWorkingDirectory(image, workingDirectory);

                        return (command, image);
                    }

                    var classId = ElementValue(action, "ClassId");
                    var server = ComServerRegistry.ResolveServer(classId);
                    if (string.IsNullOrEmpty(server))
                        continue;

                    var name = ComServerRegistry.ResolveName(classId);
                    var label = string.IsNullOrWhiteSpace(name)
                        ? ComServerRegistry.Normalize(classId)
                        : $"{name} {ComServerRegistry.Normalize(classId)}";
                    return ($"COM: {label}", server);
                }
                catch
                {
                    // A single unreadable action must not lose the rest.
                }
            }
        }

        return ("", "");
    }

    private static XElement? ElementLocal(XElement parent, string localName)
    {
        foreach (var child in parent.Elements())
        {
            if (string.Equals(child.Name.LocalName, localName, StringComparison.Ordinal))
                return child;
        }
        return null;
    }

    private static string? ElementValue(XElement parent, string localName) =>
        ElementLocal(parent, localName)?.Value;

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int ParseInt(string? value) =>
        int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
}
