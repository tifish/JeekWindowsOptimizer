using JeekTools;

namespace JeekWindowsOptimizer.Mcp;

/// <summary>Registers this GUI build for the fixed per-user MCP adapter.</summary>
internal static class McpAdapterRegistration
{
    private static bool IsDebugBuild { get; } =
#if DEBUG
        true;
#else
        false;
#endif

    private static string WorkspaceRoot { get; } = Path.GetFullPath(
        Path.Combine(AppPaths.ProgramDir, ".."));

    private static string InstanceId { get; } = IsDebugBuild
        ? McpPipeNames.InstanceId(AppPaths.ProgramDir)
        : "release";

    private static string McpPipeName { get; } =
        McpPipeNames.ForCurrentBuild(AppPaths.ProgramDir);

    public static McpRegisteredInstance RegisterCurrentInstance()
    {
        var sourceAdapter = Path.Combine(AppContext.BaseDirectory, "JeekWindowsOptimizerMcp.exe");
        if (!McpAdapterRegistry.EnsureAdapterInstalled(sourceAdapter, allowUpdate: true))
        {
            throw new IOException("Could not install the fixed JeekWindowsOptimizer MCP adapter.");
        }

        var appPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(appPath))
            throw new InvalidOperationException("The current JeekWindowsOptimizer executable path is unavailable.");

        var registration = new McpRegisteredInstance(
            InstanceId,
            appPath,
            McpPipeName,
            McpPipeName,
            IsDebugBuild,
            WorkspaceRoot);
        McpAdapterRegistry.WriteInstance(registration);
        return registration;
    }
}
