using JeekTools;

namespace JeekWindowsOptimizer;

/// <summary>Reads the target of a Windows shortcut without launching it.</summary>
public static class ShellLinkResolver
{
    /// <summary>
    ///     Resolves a .lnk file's target path and arguments. Returns false when the file is not a
    ///     shortcut or cannot be read.
    /// </summary>
    public static bool TryResolve(string linkPath, out string targetPath, out string arguments) =>
        TryResolve(linkPath, out targetPath, out arguments, out _);

    /// <summary>
    ///     Resolves a .lnk file's target path, arguments, and working directory. Returns false when
    ///     the file is not a shortcut or cannot be read.
    /// </summary>
    public static bool TryResolve(
        string linkPath,
        out string targetPath,
        out string arguments,
        out string workingDirectory
    )
    {
        targetPath = "";
        arguments = "";
        workingDirectory = "";

        if (string.IsNullOrWhiteSpace(linkPath) || !File.Exists(linkPath))
            return false;

        var resolved = ShellLinkHelper.Resolve(linkPath);
        var path = resolved.TargetPath ?? "";
        var args = resolved.Arguments ?? "";
        var workDir = resolved.WorkingDirectory ?? "";

        if (path.Length == 0)
            return false;

        targetPath = path;
        arguments = args;
        workingDirectory = workDir;
        return true;
    }
}
