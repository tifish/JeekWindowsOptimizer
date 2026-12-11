using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Jeek.Avalonia.Localization;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

/// <summary>
///     Shell known folders (Desktop, Documents, ...): current path lookup and
///     redirection through <c>IKnownFolderManager::Redirect</c> via source-generated COM.
/// </summary>
public static partial class KnownFolders
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(KnownFolders));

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
    ) => RedirectWithFlags(folderId, targetPath, ownerWindow, KF_REDIRECT_COPY_CONTENTS | KF_REDIRECT_DEL_SOURCE_CONTENTS);

    /// <summary>
    ///     Updates the shell's known-folder registration (registry, Explorer pins, libraries, and
    ///     <c>Local*</c> twins) without asking the shell's single-threaded <c>IFileOperation</c>
    ///     to copy or delete files. Call after files have already been copied to <paramref name="targetPath" />.
    /// </summary>
    public static Task<(bool Succeeded, string? Error)> RedirectMetadataOnly(
        Guid folderId,
        string targetPath,
        IntPtr ownerWindow = default
    ) => RedirectWithFlags(folderId, targetPath, ownerWindow, flags: 0);

    private static Task<(bool Succeeded, string? Error)> RedirectWithFlags(
        Guid folderId,
        string targetPath,
        IntPtr ownerWindow,
        uint flags
    )
    {
        var completion = new TaskCompletionSource<(bool, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(RedirectCore(folderId, targetPath, ownerWindow, flags));
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"IKnownFolderManager::Redirect threw: folder={folderId:B} target={targetPath}");
                completion.SetResult((false, $"{ex.GetType().Name}: {ex.Message}"));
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
        IntPtr ownerWindow,
        uint flags
    )
    {
        var manager = CreateManager(out var createHr);
        if (manager is null)
        {
            Log.ZLogWarning($"CoCreateInstance(KnownFolderManager) failed: hr=0x{createHr:X8} ({DescribeHResult(createHr)})");
            return (false, $"CoCreateInstance: " + string.Format(Localizer.Get("ErrorCodeLine"), $"0x{createHr:X8}", DescribeHResult(createHr)));
        }

        var stopwatch = Stopwatch.StartNew();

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

        stopwatch.Stop();
        var shellText = error?.Trim() ?? "";
        if (hr == 0)
        {
            Log.ZLogInformation($"IKnownFolderManager::Redirect succeeded: folder={folderId:B} target={targetPath} elapsed={stopwatch.ElapsedMilliseconds}ms");
            return (true, null);
        }

        // The shell's own text can be as vague as "Unexpected error from PerformRedirection";
        // the HRESULT is the only clue to what actually failed, so it is never dropped.
        Log.ZLogWarning($"IKnownFolderManager::Redirect failed: folder={folderId:B} target={targetPath} flags=0x{flags:X} hwnd={(ownerWindow == 0 ? "none" : "set")} hr=0x{hr:X8} ({DescribeHResult(hr)}) shellText=\"{shellText}\" elapsed={stopwatch.ElapsedMilliseconds}ms");
        var codeLine = string.Format(Localizer.Get("ErrorCodeLine"), $"0x{hr:X8}", DescribeHResult(hr));
        return (false, shellText.Length == 0 ? codeLine : $"{shellText}\n{codeLine}");
    }

    /// <summary>
    ///     The system's own text for an HRESULT (localized by Windows), e.g. "Access is denied."
    ///     for 0x80070005; for Win32 HRESULTs the plain Win32 code is looked up as well.
    /// </summary>
    public static string DescribeHResult(int hr)
    {
        var message = SystemMessage(hr);
        if (message.Length == 0 && (hr & 0xFFFF0000) == unchecked((int)0x80070000))
            message = SystemMessage(hr & 0xFFFF);
        return message.Length == 0 ? $"HRESULT 0x{hr:X8}" : message;

        static string SystemMessage(int code)
        {
            var text = Marshal.GetPInvokeErrorMessage(code)?.Trim() ?? "";
            return text.StartsWith("Unknown error", StringComparison.OrdinalIgnoreCase) ? "" : text;
        }
    }

    /// <summary>The raw (unexpanded) per-user registry value behind a known folder, for diagnostics.</summary>
    public static string? GetRawUserShellFolderValue(Guid folderId)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(UserShellFoldersKey);
            if (key is null)
                return null;
            foreach (var name in LegacyValueNames(folderId).Append(folderId.ToString("B").ToUpperInvariant()))
            {
                if (key.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) is string value)
                    return $"{name}={value}";
            }
            return "(none)";
        }
        catch (Exception ex)
        {
            return $"(unreadable: {ex.Message})";
        }
    }

    public static Guid? GetLocalTwin(Guid folderId) => LocalTwins.TryGetValue(folderId, out var twin) ? twin : null;

    private static IEnumerable<string> LegacyValueNames(Guid folderId)
    {
        if (folderId == Desktop) yield return "Desktop";
        else if (folderId == Documents) yield return "Personal";
        else if (folderId == Pictures) yield return "My Pictures";
        else if (folderId == Music) yield return "My Music";
        else if (folderId == Videos) yield return "My Video";
    }

    /// <summary>
    ///     Points a known folder at <paramref name="path" /> without moving anything; the
    ///     registry half of a redirect. Returns the HRESULT.
    /// </summary>
    public static int SetPath(Guid folderId, string path)
    {
        return SHSetKnownFolderPath(in folderId, 0, 0, path);
    }

    /// <summary>
    ///     Moves the <c>Local*</c> twin along when it still resolves to the old location, as
    ///     the shell's redirect does for known folders found at the source. Best effort.
    /// </summary>
    public static void FollowLocalTwin(Guid folderId, string oldPath, string newPath)
    {
        if (!LocalTwins.TryGetValue(folderId, out var twin))
            return;

        var twinPath = GetPath(twin);
        if (string.IsNullOrEmpty(twinPath) || !PathsEqual(twinPath, oldPath))
            return;

        SetPath(twin, newPath);
    }

    public static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase
            );
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     Registers a throwaway per-user known folder at <c>%USERPROFILE%\relativePath</c>
    ///     so the debug probe can exercise real redirects without touching the user's own
    ///     folders. Needs elevation (the definition lives under HKLM).
    /// </summary>
    internal static int RegisterSandboxFolder(Guid folderId, string name, string relativePath)
    {
        var manager = CreateManager(out var createHr);
        if (manager is null)
            return createHr;

        // KNOWNFOLDER_DEFINITION, 64-bit layout.
        var definition = Marshal.AllocHGlobal(112);
        var namePtr = Marshal.StringToCoTaskMemUni(name);
        var relativePtr = Marshal.StringToCoTaskMemUni(relativePath);
        try
        {
            for (var offset = 0; offset < 112; offset += 8)
                Marshal.WriteInt64(definition, offset, 0);
            Marshal.WriteInt32(definition, 0, 4); // KF_CATEGORY_PERUSER
            Marshal.WriteIntPtr(definition, 8, namePtr);
            var profile = ProfileFolderId.ToByteArray();
            Marshal.Copy(profile, 0, definition + 24, profile.Length);
            Marshal.WriteIntPtr(definition, 40, relativePtr);
            return manager.RegisterFolder(in folderId, definition);
        }
        finally
        {
            Marshal.FreeCoTaskMem(relativePtr);
            Marshal.FreeCoTaskMem(namePtr);
            Marshal.FreeHGlobal(definition);
        }
    }

    /// <summary>Removes a sandbox folder's definition and any per-user path it left behind.</summary>
    internal static int UnregisterSandboxFolder(Guid folderId)
    {
        var valueName = folderId.ToString("B").ToUpperInvariant();
        foreach (var keyPath in new[] { UserShellFoldersKey, ShellFoldersKey })
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(keyPath, writable: true);
                key?.DeleteValue(valueName, throwOnMissingValue: false);
            }
            catch
            {
                // Leftover per-user value only.
            }
        }

        var manager = CreateManager(out var createHr);
        return manager?.UnregisterFolder(in folderId) ?? createHr;
    }

    private static readonly Guid ProfileFolderId = new("5E6C858F-0E22-4760-9AFE-EA3317B67173");

    private static IKnownFolderManager? CreateManager(out int hr)
    {
        hr = CoCreateInstance(
            ClsidKnownFolderManager,
            0,
            ClsctxInprocServer,
            IidIKnownFolderManager,
            out var ptr);
        if (hr < 0 || ptr == 0)
            return null;

        try
        {
            return (IKnownFolderManager)ComWrappers.GetOrCreateObjectForComInstance(ptr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHSetKnownFolderPath(in Guid rfid, uint dwFlags, nint hToken, string pszPath);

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
