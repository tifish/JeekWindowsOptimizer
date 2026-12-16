namespace JeekWindowsOptimizer;

public class ScheduledTaskItem : OptimizationItem
{
    public override string GroupNameKey { get; }
    public override string NameKey { get; }
    public override string DescriptionKey { get; }

    private readonly List<TaskPatternEntry> _entries = [];
    private readonly Dictionary<string, TaskState> _taskStates = new(
        StringComparer.OrdinalIgnoreCase
    );

    public ScheduledTaskItem(
        string groupNameKey,
        string nameKey,
        string descriptionKey,
        OptimizationItemCategory category
    )
    {
        GroupNameKey = groupNameKey;
        NameKey = nameKey;
        DescriptionKey = descriptionKey;
        Category = category;
    }

    public void AddTask(string taskPath, bool defaultEnabled)
    {
        _entries.Add(
            new TaskPatternEntry(
                taskPath,
                defaultEnabled,
                WindowsScheduledTask.IsWildcardPattern(taskPath)
            )
        );
    }

    /// <summary>
    /// Returns true if at least one configured task (literal or wildcard-matched) exists on this machine.
    /// </summary>
    public Task<bool> AnyTaskExists()
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => ResolveExistingTasks().Count > 0
        );
    }

    internal IReadOnlyList<string> GetResolvedTaskPaths()
    {
        return ResolveExistingTasks().Select(t => t.TaskPath).ToList();
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var existing = ResolveExistingTasks();
                var manageable = FilterManageableTasks(existing);
                if (manageable.Count == 0)
                {
                    // Only missing/protected tasks: treat as already optimized so the item
                    // does not stick as permanently "not optimized".
                    return existing.Count > 0;
                }

                var allDisabled = true;
                foreach (var task in manageable)
                {
                    // Prefer live state as restore target when the task is currently enabled.
                    if (WindowsScheduledTask.IsEnabled(task.TaskPath))
                    {
                        allDisabled = false;
                        task.RestoreEnabled = true;
                    }
                    else if (!task.RestoreEnabledKnown)
                    {
                        task.RestoreEnabled = task.DefaultEnabled;
                    }
                    task.RestoreEnabledKnown = true;
                }

                return allDisabled;
            }
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var manageable = FilterManageableTasks(ResolveExistingTasks());
                if (manageable.Count == 0)
                    return false;

                var ok = true;
                foreach (var task in manageable)
                {
                    if (value)
                    {
                        if (WindowsScheduledTask.IsEnabled(task.TaskPath))
                        {
                            task.RestoreEnabled = true;
                            task.RestoreEnabledKnown = true;
                        }

                        var result = WindowsScheduledTask.TrySetEnabled(
                            task.TaskPath,
                            enabled: false
                        );
                        if (result == WindowsScheduledTask.SetEnabledResult.AccessDenied)
                        {
                            task.Unmanageable = true;
                            continue;
                        }

                        if (result != WindowsScheduledTask.SetEnabledResult.Success)
                            ok = false;
                    }
                    else
                    {
                        var restore = task.RestoreEnabledKnown
                            ? task.RestoreEnabled
                            : task.DefaultEnabled;
                        var result = WindowsScheduledTask.TrySetEnabled(task.TaskPath, restore);
                        if (result == WindowsScheduledTask.SetEnabledResult.AccessDenied)
                        {
                            task.Unmanageable = true;
                            continue;
                        }

                        if (result != WindowsScheduledTask.SetEnabledResult.Success)
                            ok = false;
                    }
                }

                // Re-evaluate after possible Unmanageable markings.
                manageable = FilterManageableTasks(ResolveExistingTasks());
                if (manageable.Count == 0)
                    return false;

                return ok
                    && manageable.All(t =>
                        value
                            ? WindowsScheduledTask.IsDisabled(t.TaskPath)
                            : WindowsScheduledTask.IsEnabled(t.TaskPath)
                                == (
                                    t.RestoreEnabledKnown ? t.RestoreEnabled : t.DefaultEnabled
                                )
                    );
            }
        );
    }

    private List<TaskState> ResolveExistingTasks()
    {
        var resolved = new List<TaskState>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in _entries)
        {
            if (entry.IsPattern)
            {
                foreach (var concretePath in WindowsScheduledTask.FindMatchingTasks(entry.TaskPath))
                {
                    if (seen.Add(concretePath))
                        resolved.Add(GetOrCreateState(concretePath, entry.DefaultEnabled));
                }
            }
            else if (
                WindowsScheduledTask.Exists(entry.TaskPath)
                && seen.Add(entry.TaskPath)
            )
            {
                resolved.Add(GetOrCreateState(entry.TaskPath, entry.DefaultEnabled));
            }
        }

        return resolved;
    }

    private TaskState GetOrCreateState(string concreteTaskPath, bool defaultEnabled)
    {
        if (!_taskStates.TryGetValue(concreteTaskPath, out var state))
        {
            state = new TaskState(concreteTaskPath, defaultEnabled);
            _taskStates[concreteTaskPath] = state;
        }

        return state;
    }

    private static List<TaskState> FilterManageableTasks(List<TaskState> existing)
    {
        var list = new List<TaskState>();
        foreach (var task in existing)
        {
            if (task.Unmanageable)
                continue;

            // Some system tasks (e.g. SdbinstMergeDbTask or other users' SoftLanding tasks)
            // deny writes even to admins.
            if (!WindowsScheduledTask.CanModify(task.TaskPath))
            {
                task.Unmanageable = true;
                continue;
            }

            list.Add(task);
        }

        return list;
    }

    private readonly record struct TaskPatternEntry(
        string TaskPath,
        bool DefaultEnabled,
        bool IsPattern
    );

    private sealed class TaskState(string taskPath, bool defaultEnabled)
    {
        public string TaskPath { get; } = taskPath;
        public bool DefaultEnabled { get; } = defaultEnabled;
        public bool RestoreEnabled { get; set; } = defaultEnabled;
        public bool RestoreEnabledKnown { get; set; }
        public bool Unmanageable { get; set; }
    }
}
