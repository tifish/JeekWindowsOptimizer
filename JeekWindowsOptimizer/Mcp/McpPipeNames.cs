using System.Security.Cryptography;
using System.Text;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>
/// Named-pipe naming convention shared by the app and the
/// <c>JeekWindowsOptimizerMcp</c> stdio adapter. Compiled into both (the adapter
/// links this file), so the two sides can never drift.
///
/// Release builds use the bare pipe name; Debug builds append an instance id derived
/// from the executable directory so parallel worktree instances never answer for each other.
/// </summary>
public static class McpPipeNames
{
    public const string PipeBase = "JeekWindowsOptimizer.Mcp";

    public static string InstanceId(string executableDirectory) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Normalize(executableDirectory))))[..12].ToLowerInvariant();

    public static string ForCurrentBuild(string executableDirectory) =>
#if DEBUG
        Resolve(InstanceId(executableDirectory));
#else
        PipeBase;
#endif

    public static string Resolve(string? instanceId) => Compose(PipeBase, instanceId);

    public static string Resolve(string surface, string? instanceId) => Resolve(instanceId);

    private static string Compose(string baseName, string? instanceId) =>
        string.IsNullOrWhiteSpace(instanceId) || instanceId.Equals("release", StringComparison.OrdinalIgnoreCase)
            ? baseName
            : $"{baseName}.{instanceId.Trim()}";

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
}
