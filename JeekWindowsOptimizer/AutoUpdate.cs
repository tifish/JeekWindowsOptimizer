using System.Reflection;
using JeekTools;
using JeekTools.Update;

namespace JeekWindowsOptimizer;

public enum UpdateCheckOutcome
{
    Available,
    UpToDate,
    Failed,
}

/// <summary>App-side wrapper around <see cref="JeekTools.Update.AppUpdateClient" />:
/// fixed CNB + GitHub <c>latest</c> channel, Debug builds disabled, and EXE <c>--apply-update</c> self-replacement.</summary>
public static class AutoUpdate
{
    public const string GitHubRepo = "tifish/JeekWindowsOptimizer";
    public const string CnbRepo = "tifish-dev/JeekWindowsOptimizer";
    public const string ReleaseTag = "latest";
    public const string ManifestFileName = "latest.json";
    public const string PackageFileName = "JeekWindowsOptimizer-win-x64.zip";

    private static readonly string[] PreservedPrefixes = ["config/", "logs/", "activator/", "tools/activator/"];

    private static readonly bool IsDebugBuild =
#if DEBUG
        true;
#else
        false;
#endif

    public static string UpdateRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekWindowsOptimizer",
        "Update");

    public static string PreferredSourceCachePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "JeekWindowsOptimizer",
        "update-source.json");

    private static readonly IReadOnlyList<UpdateSource> AllSources = UpdateSources.ForGitHubAndCnb(
        githubRepo: GitHubRepo,
        cnbRepo: CnbRepo,
        releaseTag: ReleaseTag,
        manifestFileName: ManifestFileName,
        packageFileName: PackageFileName);

    private static readonly IReadOnlyList<UpdateSource> GitHubOnlySources = AllSources
        .Where(s => string.Equals(s.Name, UpdateSources.GitHubName, StringComparison.OrdinalIgnoreCase))
        .ToArray();

    private static readonly AppUpdateClient Client = CreateClient(AllSources);
    private static readonly AppUpdateClient GitHubOnlyClient = CreateClient(GitHubOnlySources);

    private static AppUpdateClient CreateClient(IReadOnlyList<UpdateSource> sources) => new(new UpdateOptions
    {
        Sources = sources,
        AppExeName = "JeekWindowsOptimizer.exe",
        StagingRoot = UpdateRoot,
        PreferredSourceCachePath = PreferredSourceCachePath,
        UserAgent = $"JeekWindowsOptimizer/{LocalCommitCount}",
        Disabled = IsDebugBuild,
    });

    private static AppUpdateClient GetClient(bool disableMirror) =>
        disableMirror && GitHubOnlySources.Count > 0 ? GitHubOnlyClient : Client;

    private static bool _disableMirror;
    private static UpdateCheckResult? _lastCheck;

    public static int LocalCommitCount { get; } = UpdateVersion.ReadEntryAssemblyMajor();
    public static DateTimeOffset? BuildTime { get; } = UpdateVersion.ReadBuildTime(Assembly.GetEntryAssembly());
    public static string? BuildTimeText { get; } = UpdateVersion.FormatBuildTime(BuildTime);
    public static string DisplayVersion { get; } = UpdateVersion.FormatVersionDisplay(LocalCommitCount, BuildTime);
    public static string StagedExePath { get; private set; } = "";
    public static int RemoteCommitCount { get; private set; }
    public static string FailureReason { get; private set; } = "";

    public static bool IsUpdatePayloadFile(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var prefix in PreservedPrefixes)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    public static void CleanUp() => Client.CleanUp(AppPaths.ProgramDir);

    public static async Task<UpdateCheckOutcome> HasUpdateAsync(bool disableMirror, CancellationToken cancellationToken = default)
    {
        _disableMirror = disableMirror;
        FailureReason = "";
        if (IsDebugBuild)
            return UpdateCheckOutcome.UpToDate;

        try
        {
            var result = await GetClient(disableMirror).CheckAsync(allowDevCheck: false, cancellationToken).ConfigureAwait(false);
            _lastCheck = result;
            if (result is null)
            {
                RemoteCommitCount = LocalCommitCount;
                return UpdateCheckOutcome.UpToDate;
            }

            RemoteCommitCount = result.Manifest.Version;
            return UpdateCheckOutcome.Available;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return UpdateCheckOutcome.Failed;
        }
    }

    public static async Task<bool> DownloadAndStageAsync(Action<double>? progressCallback = null, CancellationToken cancellationToken = default)
    {
        StagedExePath = "";
        FailureReason = "";
        if (_lastCheck is not { } check)
        {
            FailureReason = "No update check result available.";
            return false;
        }

        try
        {
            if (_disableMirror)
            {
                var githubOnly = check.Sources
                    .Where(s => string.Equals(s.Name, UpdateSources.GitHubName, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (githubOnly.Length > 0)
                    check = check with { Sources = githubOnly };
            }

            var progress = progressCallback is null
                ? null
                : new Progress<UpdateDownloadProgress>(p =>
                {
                    if (p.TotalBytes is > 0)
                        progressCallback((double)p.ReceivedBytes / p.TotalBytes.Value * 100);
                });

            var (stagedExe, _) = await GetClient(_disableMirror).DownloadAndStageAsync(check, progress, cancellationToken).ConfigureAwait(false);
            StagedExePath = stagedExe;
            return true;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return false;
        }
    }

    public static bool LaunchUpdate()
    {
        if (IsDebugBuild || string.IsNullOrEmpty(StagedExePath))
            return false;

        try
        {
            if (!SelfUpdateApplier.IsDirectoryWritable(AppPaths.ProgramDir))
            {
                FailureReason = $"Program directory is not writable: {AppPaths.ProgramDir}";
                return false;
            }

            Client.LaunchApplyUpdate(StagedExePath, AppPaths.ProgramDir);
            return true;
        }
        catch (Exception ex)
        {
            FailureReason = ex.Message;
            return false;
        }
    }

    public static int GetLocalCommitCount() => LocalCommitCount;
}
