using JeekTools;

namespace JeekWindowsOptimizer;

/// <summary>Reads the target of a Windows shortcut without launching it.</summary>
public static class ShellLinkResolver
{
    /// <summary>
    ///     Resolves a .lnk file's target path and arguments. Returns false when the file is not a
    ///     shortcut or cannot be read.
    /// </summary>
    public static bool TryResolve(string linkPath, out string targetPath, out string arguments)
    {
        targetPath = "";
        arguments = "";

        if (string.IsNullOrWhiteSpace(linkPath) || !File.Exists(linkPath))
            return false;

        var resolved = ShellLinkHelper.Resolve(linkPath);
        var path = resolved.TargetPath ?? "";
        var args = resolved.Arguments ?? "";

        if (path.Length == 0 && args.Length == 0)
            return false;

        targetPath = path;
        arguments = args;
        return true;
    }
}
