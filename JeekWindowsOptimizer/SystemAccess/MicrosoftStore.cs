using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public static class MicrosoftStore
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MicrosoftStore));
    private static readonly Lock InitLock = new();

    private static Task? _initialization;
    private static volatile HashSet<string>? _installedPackageNames;

    public static Task Initialize()
    {
        lock (InitLock)
            return _initialization ??= InitializeCore(recordTiming: true);
    }

    public static async Task RefreshSnapshot()
    {
        await Initialize();
        Task refreshTask;
        lock (InitLock)
        {
            refreshTask = InitializeCore(recordTiming: false);
            _initialization = refreshTask;
        }
        await refreshTask;
    }

    public static long InitializeMilliseconds { get; private set; }

    private static async Task InitializeCore(bool recordTiming)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await InitializeSnapshot();
        }
        finally
        {
            if (recordTiming)
                InitializeMilliseconds = stopwatch.ElapsedMilliseconds;
        }
    }

    private static async Task InitializeSnapshot()
    {
        await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                try
                {
                    var result = await PowerShellRunner.RunAsync(
                        "Get-AppxPackage | ForEach-Object { $_.Name }",
                        timeoutMs: 60_000
                    );
                    var names = PowerShellRunner.SplitLines(result.StdOut);
                    if (!result.Succeeded || names.Count == 0)
                    {
                        _installedPackageNames = null;
                        Log.ZLogWarning($"Package list unavailable, falling back to per-package queries");
                    }
                    else
                    {
                        _installedPackageNames = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
                    }
                }
                catch (Exception e)
                {
                    _installedPackageNames = null;
                    Log.ZLogError(e, $"Failed to list installed packages");
                }
            }
        );
    }

    public static async Task<bool> IsPackageInstalled(string packageName)
    {
        await Initialize();
        var snapshot = _installedPackageNames;
        return snapshot is not null
            ? snapshot.Contains(packageName)
            : await HasPackage(packageName);
    }

    public static async Task<string> Describe(string packageName)
    {
        await Initialize();
        var snapshot = _installedPackageNames;
        var live = await HasPackage(packageName);
        var quoted = PowerShellRunner.QuoteSingle(packageName);
        var states = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                var script =
                    $"$name = {quoted}; "
                    + "Get-AppxPackage -AllUsers -Name $name | ForEach-Object { $p = $_; "
                    + "$p.PackageUserInformation | ForEach-Object { "
                    + "\"$($p.PackageFullName) $($_.UserSecurityId.Sid) $($_.InstallState)\" } }; "
                    + "Get-AppxProvisionedPackage -Online | Where-Object DisplayName -eq $name | "
                    + "ForEach-Object { \"provisioned $($_.PackageName)\" }";
                var result = await PowerShellRunner.RunAsync(script, timeoutMs: 30_000);
                return string.Join(
                    Environment.NewLine,
                    PowerShellRunner.SplitLines(result.StdOut).Select(line => $"  {line}")
                );
            }
        );
        return $"snapshot={(snapshot is null ? "unavailable" : snapshot.Contains(packageName))} "
            + $"installed_live={live}{Environment.NewLine}{states}";
    }

    public static async Task<bool> HasPackage(string packageName)
    {
        var quoted = PowerShellRunner.QuoteSingle(packageName);
        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                var result = await PowerShellRunner.RunAsync(
                    $"if (@(Get-AppxPackage -Name {quoted}).Count -gt 0) {{ 'true' }} else {{ 'false' }}",
                    timeoutMs: 30_000
                );
                if (!result.Succeeded)
                    throw new InvalidOperationException(
                        $"Failed to check if package {packageName} exists: {result.StdErr.Trim()}"
                    );
                return result.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
            }
        );
    }

    public static async Task UninstallPackage(string packageName)
    {
        var quoted = PowerShellRunner.QuoteSingle(packageName);
        await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            async () =>
            {
                var result = await PowerShellRunner.RunAsync(
                    $"Get-AppxPackage -Name {quoted} | Remove-AppxPackage",
                    timeoutMs: 60_000
                );
                if (!string.IsNullOrWhiteSpace(result.StdErr))
                    Log.ZLogWarning($"Uninstalling {packageName}: {result.StdErr.Trim()}");
            }
        );
    }
}
