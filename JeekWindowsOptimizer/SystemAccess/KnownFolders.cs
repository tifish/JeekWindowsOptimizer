using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace JeekWindowsOptimizer;

/// <summary>
///     Shell known folders (Desktop, Documents, ...): current path lookup and
///     redirection through <c>IKnownFolderManager::Redirect</c> via source-generated COM.
/// </summary>
public static partial class KnownFolders
{
    public static readonly Guid Desktop = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
    public static readonly Guid Documents = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7");
    public static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");
    public static readonly Guid Pictures = new("33E28130-4E1E-4676-835A-98395C3BC3BB");
    public static readonly Guid Music = new("4BD8D571-6D19-48D3-BE97-422220080E43");
    public static readonly Guid Videos = new("18989B1D-99B5-455B-841C-AB7C74E4DDFC");

    private static readonly Dictionary<Guid, Guid> LocalTwins = new()
    {
        [Documents] = new("F42EE2D3-909F-4907-8871-4C22FC0BF756"),
        [Downloads] = new("7D83EE9B-2244-4E70-B1F5-5393042AF1E4"),
        [Pictures] = new("0DDD015D-B06C-45D5-8C4C-F59713854639"),
        [Music] = new("A0C69A99-21C8-4671-8703-7934162FCF1D"),
        [Videos] = new("35286A68-3C57-41A1-BBB1-0EAE73D76C95"),
    };

    private const string UserShellFoldersKey =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders";
    private const string ShellFoldersKey =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders";

    private const uint KF_FLAG_DONT_VERIFY = 0x00004000;
    private const uint KF_REDIRECT_COPY_CONTENTS = 0x00000200;
    private const uint KF_REDIRECT_DEL_SOURCE_CONTENTS = 0x00000400;
    private const uint ClsctxInprocServer = 0x1;

    private static readonly Guid ClsidKnownFolderManager = new("4df0c730-df9d-4ae3-9153-aa6b82e9795a");
    private static readonly Guid IidIKnownFolderManager = new("8BE2D872-86AA-4d47-B776-32CCA40C7018");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    public static void ClearLocalTwinOverride(Guid folderId)
    {
        if (!LocalTwins.TryGetValue(folderId, out var twin))
            return;

        var valueName = twin.ToString("B").ToUpperInvariant();
        foreach (var keyPath in new[] { UserShellFoldersKey, ShellFoldersKey })
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                key?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            catch
            {
                // Cosmetic cleanup only.
            }
        }
    }

    public static string? GetPath(Guid folderId)
    {
        var hr = SHGetKnownFolderPath(ref folderId, KF_FLAG_DONT_VERIFY, IntPtr.Zero, out var pathPtr);
        if (hr != 0 || pathPtr == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringUni(pathPtr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    public static Task<(bool Succeeded, string? Error)> Redirect(
        Guid folderId,
        string targetPath,
        IntPtr ownerWindow = default
    )
    {
        var completion = new TaskCompletionSource<(bool, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(RedirectCore(folderId, targetPath, ownerWindow));
            }
            catch (Exception ex)
            {
                completion.SetResult((false, ex.Message));
            }
        })
        {
            IsBackground = true,
            Name = "KnownFolderRedirect",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        return completion.Task;
    }

    public static string? ValidateRedirectTarget(Guid folderId, string currentPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathRooted(targetPath))
            return "Target path must be absolute.";

        var root = Path.GetPathRoot(targetPath);
        if (string.IsNullOrEmpty(root))
            return "Target path has no drive.";

        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
                return $"Drive {drive.Name} is not ready.";
            if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return $"Drive {drive.Name} is {drive.DriveFormat}; known folders need NTFS.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }

        var normalizedTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        if (string.Equals(normalizedTarget, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return "A drive root cannot be a known folder.";

        if (!string.IsNullOrEmpty(currentPath))
        {
            var normalizedCurrent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath));
            if (string.Equals(normalizedTarget, normalizedCurrent, StringComparison.OrdinalIgnoreCase))
                return "The folder is already there.";
            if (normalizedTarget.StartsWith(normalizedCurrent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return "The target is inside the folder being moved.";
        }

        foreach (var otherId in new[] { Desktop, Documents, Downloads, Pictures, Music, Videos })
        {
            if (otherId == folderId)
                continue;
            var otherPath = GetPath(otherId);
            if (string.IsNullOrEmpty(otherPath))
                continue;
            var normalizedOther = Path.TrimEndingDirectorySeparator(Path.GetFullPath(otherPath));
            if (string.Equals(normalizedTarget, normalizedOther, StringComparison.OrdinalIgnoreCase))
                return $"The target is already used by another user folder ({otherPath}).";
        }

        return null;
    }

    private static (bool Succeeded, string? Error) RedirectCore(
        Guid folderId,
        string targetPath,
        IntPtr ownerWindow
    )
    {
        var flags = KF_REDIRECT_COPY_CONTENTS | KF_REDIRECT_DEL_SOURCE_CONTENTS;

        var createHr = CoCreateInstance(
            ClsidKnownFolderManager,
            0,
            ClsctxInprocServer,
            IidIKnownFolderManager,
            out var ptr);
        if (createHr < 0 || ptr == 0)
            return (false, Marshal.GetExceptionForHR(createHr)?.Message ?? $"CoCreateInstance failed: 0x{createHr:X8}");

        IKnownFolderManager manager;
        try
        {
            manager = (IKnownFolderManager)ComWrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }

        var hr = manager.Redirect(
            in folderId,
            ownerWindow,
            flags,
            targetPath,
            0,
            IntPtr.Zero,
            out var errorPtr
        );

        string? error = null;
        if (errorPtr != IntPtr.Zero)
        {
            error = Marshal.PtrToStringUni(errorPtr);
            Marshal.FreeCoTaskMem(errorPtr);
        }

        if (hr == 0)
            return (true, null);

        return (false, string.IsNullOrWhiteSpace(error)
            ? Marshal.GetExceptionForHR(hr)?.Message ?? $"HRESULT 0x{hr:X8}"
            : error);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [DllImport("Shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        ref Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath
    );

    [GeneratedComInterface]
    [Guid("8BE2D872-86AA-4d47-B776-32CCA40C7018")]
    internal partial interface IKnownFolderManager
    {
        [PreserveSig] int FolderIdFromCsidl(int nCsidl, out Guid pfid);
        [PreserveSig] int FolderIdToCsidl(in Guid rfid, out int pnCsidl);
        [PreserveSig] int GetFolderIds(out IntPtr ppKFId, out uint pCount);
        [PreserveSig] int GetFolder(in Guid rfid, out IntPtr ppkf);
        [PreserveSig] int GetFolderByName([MarshalAs(UnmanagedType.LPWStr)] string pszCanonicalName, out IntPtr ppkf);
        [PreserveSig] int RegisterFolder(in Guid rfid, IntPtr pKFD);
        [PreserveSig] int UnregisterFolder(in Guid rfid);
        [PreserveSig] int FindFolderFromPath([MarshalAs(UnmanagedType.LPWStr)] string pszPath, int mode, out IntPtr ppkf);
        [PreserveSig] int FindFolderFromIDList(IntPtr pidl, out IntPtr ppkf);

        [PreserveSig]
        int Redirect(
            in Guid rfid,
            IntPtr hwnd,
            uint flags,
            [MarshalAs(UnmanagedType.LPWStr)] string pszTargetPath,
            uint cFolders,
            IntPtr pExclusion,
            out IntPtr ppszError
        );
    }
}
