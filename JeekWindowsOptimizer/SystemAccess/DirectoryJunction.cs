using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JeekWindowsOptimizer;

/// <summary>
///     Parsed metadata for an NTFS reparse point.
/// </summary>
internal readonly record struct ReparsePointInfo(
    uint Tag,
    string? SubstituteName,
    string? PrintName,
    bool IsRelativeSymlink
)
{
    public const uint TagMountPoint = 0xA0000003u;
    public const uint TagSymlink = 0xA000000Cu;
    public const uint TagWof = 0x80000017u;
    public const uint TagAppExecLink = 0x8000001Bu;
    public const uint TagNameSurrogateMask = 0x20000000u;

    public bool IsMountPoint => Tag == TagMountPoint;
    public bool IsSymlink => Tag == TagSymlink;
    public bool IsWof => Tag == TagWof;
    public bool IsAppExecLink => Tag == TagAppExecLink;
    public bool IsNameSurrogate => (Tag & TagNameSurrogateMask) != 0;
    public bool IsCloudPlaceholder => DirectoryJunction.IsCloudReparseTag(Tag);

    /// <summary>
    ///     Human-usable target path with the NT <c>\??\</c> prefix removed when present.
    ///     Returns <see cref="PrintName" /> when available and non-empty; otherwise derives from <see cref="SubstituteName" />.
    /// </summary>
    public string? EffectiveTarget
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(PrintName))
                return DirectoryJunction.StripNtPrefix(PrintName);
            if (!string.IsNullOrWhiteSpace(SubstituteName))
                return DirectoryJunction.StripNtPrefix(SubstituteName);
            return null;
        }
    }

    /// <summary>True when this mount point points to a volume GUID (<c>\??\Volume{...}\</c>) rather than a drive path.</summary>
    public bool IsVolumeMountPoint =>
        IsMountPoint
        && !string.IsNullOrEmpty(SubstituteName)
        && SubstituteName.Contains(@"Volume{", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
///     AOT-safe Unicode NTFS Directory Junction (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) and reparse-point reader/writer.
///     Uses <see cref="LibraryImportAttribute" /> with UTF-16 marshalling, <c>\\?\</c> extended-length paths,
///     proper <see cref="SafeFileHandle.IsInvalid" /> checks, and writes both <c>SubstituteName</c>
///     (<c>\??\&lt;Target&gt;</c>) and <c>PrintName</c> (<c>&lt;Target&gt;</c>).
/// </summary>
internal static partial class DirectoryJunction
{
    internal const uint IoReparseTagMountPoint = ReparsePointInfo.TagMountPoint;
    internal const uint IoReparseTagSymlink = ReparsePointInfo.TagSymlink;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileReadAttributes = 0x00000080;

    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;

    private const uint OpenExisting = 3;

    private const uint FileAttributeReadOnly = 0x00000001;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;

    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    private const uint FsctlSetReparsePoint = 0x000900A4;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint FsctlDeleteReparsePoint = 0x000900AC;

    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotAReparsePoint = 4390;

    private const int MaxReparseDataBufferSize = 16 * 1024;
    private const uint SymlinkFlagRelative = 0x00000001;
    private const string NonInterpretedPrefix = @"\??\";

    internal static bool IsCloudReparseTag(uint tag) => (tag & 0xFFFF0FFFu) == 0x9000001Au;

    internal static bool IsStandardLocalDrivePath(string? path) =>
        !string.IsNullOrEmpty(path)
        && path.Length >= 3
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] == '\\';

    internal static string StripNtPrefix(string path)
    {
        var current = path.Replace('/', '\\');
        while (true)
        {
            if (current.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase)
                || current.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
                || current.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                current = @"\\" + current[8..];
                break;
            }
            if (current.StartsWith(NonInterpretedPrefix, StringComparison.Ordinal)
                || current.StartsWith(@"\\?\", StringComparison.Ordinal)
                || current.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                current = current[4..];
                continue;
            }
            break;
        }
        return current;
    }

    internal static string NormalizeDisplayPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("Path must not be empty.", nameof(path));

        var slashNormalized = trimmed.Replace('/', '\\');
        var hadDevicePrefix = slashNormalized.StartsWith(NonInterpretedPrefix, StringComparison.Ordinal)
            || slashNormalized.StartsWith(@"\\?\", StringComparison.Ordinal)
            || slashNormalized.StartsWith(@"\\.\", StringComparison.Ordinal);

        var stripped = StripNtPrefix(slashNormalized);
        if (hadDevicePrefix && !Path.IsPathFullyQualified(stripped))
            return slashNormalized.TrimEnd('\\');

        var full = StripNtPrefix(Path.GetFullPath(stripped));
        return full.Length > 3 ? Path.TrimEndingDirectorySeparator(full) : full;
    }

    /// <summary>
    ///     Returns true when <paramref name="path" /> exists as a directory junction
    ///     (<c>IO_REPARSE_TAG_MOUNT_POINT</c>) targeting a directory path (excluding bare volume GUID mounts).
    /// </summary>
    public static bool Exists(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extPath = FastFileOperations.ToExtendedPath(path);
        var attrs = GetFileAttributesW(extPath);
        if (attrs == uint.MaxValue
            || (attrs & FileAttributeDirectory) == 0
            || (attrs & FileAttributeReparsePoint) == 0)
            return false;

        return TryGetReparsePointInfo(extPath, out var info)
            && info.IsMountPoint
            && !info.IsVolumeMountPoint
            && !string.IsNullOrEmpty(info.EffectiveTarget);
    }

    /// <summary>Returns the normalized target directory of a junction, or <c>null</c> if not a junction.</summary>
    public static string? TryGetTarget(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var extPath = FastFileOperations.ToExtendedPath(path);
        var attrs = GetFileAttributesW(extPath);
        if (attrs == uint.MaxValue
            || (attrs & FileAttributeDirectory) == 0
            || (attrs & FileAttributeReparsePoint) == 0)
            return null;

        if (!TryGetReparsePointInfo(extPath, out var info) || !info.IsMountPoint)
            return null;

        var target = info.EffectiveTarget;
        if (string.IsNullOrWhiteSpace(target))
            return null;

        try
        {
            return info.IsVolumeMountPoint ? target : NormalizeDisplayPath(target);
        }
        catch
        {
            return target;
        }
    }

    /// <summary>Gets the target directory of a junction point or throws <see cref="IOException" />.</summary>
    public static string GetTarget(string path) =>
        TryGetTarget(path) ?? throw new IOException($"Path is not a directory junction: {path}");

    /// <summary>
    ///     Reads raw reparse metadata (tag, <c>SubstituteName</c>, <c>PrintName</c>, symlink relative flag)
    ///     for any file or directory reparse point using <c>\\?\</c> extended paths.
    /// </summary>
    public static unsafe bool TryGetReparsePointInfo(string path, out ReparsePointInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var extPath = FastFileOperations.ToExtendedPath(path);
        using var handle = OpenReparseHandleForRead(extPath, out _);
        if (handle is null || handle.IsInvalid)
            return false;

        var buffer = new byte[MaxReparseDataBufferSize];
        fixed (byte* ptr = buffer)
        {
            if (!DeviceIoControl(
                    handle,
                    FsctlGetReparsePoint,
                    IntPtr.Zero,
                    0,
                    (IntPtr)ptr,
                    (uint)buffer.Length,
                    out var bytesReturned,
                    IntPtr.Zero))
                return false;

            if (bytesReturned < 8)
                return false;

            var tag = MemoryMarshal.Read<uint>(buffer.AsSpan(0, 4));
            var dataLength = MemoryMarshal.Read<ushort>(buffer.AsSpan(4, 2));
            var totalAvailable = Math.Min((int)bytesReturned, 8 + dataLength);

            if (tag == IoReparseTagMountPoint)
            {
                if (totalAvailable < 16)
                {
                    info = new ReparsePointInfo(tag, null, null, false);
                    return true;
                }

                var subOffset = MemoryMarshal.Read<ushort>(buffer.AsSpan(8, 2));
                var subLen = MemoryMarshal.Read<ushort>(buffer.AsSpan(10, 2));
                var printOffset = MemoryMarshal.Read<ushort>(buffer.AsSpan(12, 2));
                var printLen = MemoryMarshal.Read<ushort>(buffer.AsSpan(14, 2));
                const int pathBase = 16;

                var sub = ExtractUtf16(buffer, pathBase, subOffset, subLen, totalAvailable);
                var print = ExtractUtf16(buffer, pathBase, printOffset, printLen, totalAvailable);
                info = new ReparsePointInfo(tag, sub, print, false);
                return true;
            }

            if (tag == IoReparseTagSymlink)
            {
                if (totalAvailable < 20)
                {
                    info = new ReparsePointInfo(tag, null, null, false);
                    return true;
                }

                var subOffset = MemoryMarshal.Read<ushort>(buffer.AsSpan(8, 2));
                var subLen = MemoryMarshal.Read<ushort>(buffer.AsSpan(10, 2));
                var printOffset = MemoryMarshal.Read<ushort>(buffer.AsSpan(12, 2));
                var printLen = MemoryMarshal.Read<ushort>(buffer.AsSpan(14, 2));
                var flags = MemoryMarshal.Read<uint>(buffer.AsSpan(16, 4));
                const int pathBase = 20;

                var sub = ExtractUtf16(buffer, pathBase, subOffset, subLen, totalAvailable);
                var print = ExtractUtf16(buffer, pathBase, printOffset, printLen, totalAvailable);
                info = new ReparsePointInfo(tag, sub, print, (flags & SymlinkFlagRelative) != 0);
                return true;
            }

            info = new ReparsePointInfo(tag, null, null, false);
            return true;
        }
    }

    /// <summary>
    ///     Creates an NTFS directory junction at <paramref name="junctionPath" /> pointing to
    ///     <paramref name="targetDirectory" />, writing both <c>SubstituteName</c> (<c>\??\&lt;Target&gt;</c>)
    ///     and <c>PrintName</c> (<c>&lt;Target&gt;</c>). Supports Unicode, spaces, and <c>\\?\</c> long paths.
    /// </summary>
    public static unsafe void Create(string junctionPath, string targetDirectory, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(junctionPath))
            throw new ArgumentException("Junction path must not be empty.", nameof(junctionPath));
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new ArgumentException("Target directory must not be empty.", nameof(targetDirectory));

        var normalizedTarget = NormalizeDisplayPath(targetDirectory);
        var extTarget = FastFileOperations.ToExtendedPath(normalizedTarget);
        var targetAttrs = GetFileAttributesW(extTarget);
        if (targetAttrs == uint.MaxValue || (targetAttrs & FileAttributeDirectory) == 0)
            throw new IOException($"Target directory does not exist: {normalizedTarget}");

        var normalizedJunction = NormalizeDisplayPath(junctionPath);
        var extJunction = FastFileOperations.ToExtendedPath(normalizedJunction);
        var existingAttrs = GetFileAttributesW(extJunction);
        var createdNewDirectory = false;

        if (existingAttrs != uint.MaxValue)
        {
            if ((existingAttrs & FileAttributeDirectory) == 0)
                throw new IOException($"A file already exists at the junction path: {normalizedJunction}");
            if (!overwrite)
                throw new IOException($"Directory already exists at the junction path: {normalizedJunction}");
        }
        else
        {
            if (!CreateDirectoryW(extJunction, IntPtr.Zero))
                ThrowWin32(Marshal.GetLastWin32Error(), $"Unable to create junction directory '{normalizedJunction}'.");
            createdNewDirectory = true;
        }

        try
        {
            var substituteName = NonInterpretedPrefix + normalizedTarget;
            var printName = normalizedTarget;
            var subBytes = Encoding.Unicode.GetBytes(substituteName);
            var printBytes = Encoding.Unicode.GetBytes(printName);

            var reparseDataLength = 8 + subBytes.Length + 2 + printBytes.Length + 2;
            var totalBytes = 8 + reparseDataLength;
            if (totalBytes > MaxReparseDataBufferSize)
                throw new IOException($"Junction target path exceeds NTFS reparse buffer limit ({totalBytes} bytes).");

            var buffer = new byte[totalBytes];
            MemoryMarshal.Write(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
            MemoryMarshal.Write(buffer.AsSpan(4, 2), (ushort)reparseDataLength);
            MemoryMarshal.Write(buffer.AsSpan(6, 2), (ushort)0);
            MemoryMarshal.Write(buffer.AsSpan(8, 2), (ushort)0); // SubstituteNameOffset
            MemoryMarshal.Write(buffer.AsSpan(10, 2), (ushort)subBytes.Length); // SubstituteNameLength
            MemoryMarshal.Write(buffer.AsSpan(12, 2), (ushort)(subBytes.Length + 2)); // PrintNameOffset
            MemoryMarshal.Write(buffer.AsSpan(14, 2), (ushort)printBytes.Length); // PrintNameLength

            subBytes.CopyTo(buffer, 16);
            // 2-byte null terminator at 16 + subBytes.Length (already zeroed).
            printBytes.CopyTo(buffer, 16 + subBytes.Length + 2);
            // 2-byte null terminator at end (already zeroed).

            using var handle = CreateFileW(
                extJunction,
                GenericWrite,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero
            );
            if (handle.IsInvalid)
                ThrowWin32(Marshal.GetLastWin32Error(), $"Unable to open junction path '{normalizedJunction}' for write.");

            fixed (byte* ptr = buffer)
            {
                if (!DeviceIoControl(
                        handle,
                        FsctlSetReparsePoint,
                        (IntPtr)ptr,
                        (uint)totalBytes,
                        IntPtr.Zero,
                        0,
                        out _,
                        IntPtr.Zero))
                    ThrowWin32(Marshal.GetLastWin32Error(), $"FSCTL_SET_REPARSE_POINT failed for '{normalizedJunction}'.");
            }
        }
        catch
        {
            if (createdNewDirectory)
                FastFileOperations.TryDeleteEmptyDirectoryFast(extJunction, 0, out _);
            throw;
        }
    }

    /// <summary>
    ///     Deletes ONLY the junction reparse point itself (and its empty directory entry),
    ///     never following into or modifying the target directory. Safe on dangling junctions and long paths.
    ///     Does nothing if <paramref name="junctionPath" /> does not exist.
    /// </summary>
    public static unsafe void Delete(string junctionPath)
    {
        if (string.IsNullOrWhiteSpace(junctionPath))
            throw new ArgumentException("Junction path must not be empty.", nameof(junctionPath));

        var normalized = NormalizeDisplayPath(junctionPath);
        var extPath = FastFileOperations.ToExtendedPath(normalized);
        var attrs = GetFileAttributesW(extPath);
        if (attrs == uint.MaxValue)
        {
            var err = Marshal.GetLastWin32Error();
            if (err is ErrorFileNotFound or ErrorPathNotFound)
                return;
            ThrowWin32(err, $"Unable to inspect junction path '{normalized}'.");
        }

        if ((attrs & FileAttributeDirectory) == 0 || (attrs & FileAttributeReparsePoint) == 0)
            throw new IOException($"Path is not a directory junction: {normalized}");

        if (!TryGetReparsePointInfo(extPath, out var repInfo) || !repInfo.IsMountPoint)
            throw new IOException($"Path is not a directory junction: {normalized}");
        if (repInfo.IsVolumeMountPoint)
            throw new IOException($"Refusing to delete volume mount point: {normalized} ({repInfo.SubstituteName})");

        var clearedReadOnly = false;
        if ((attrs & FileAttributeReadOnly) != 0)
        {
            SetFileAttributesW(extPath, attrs & ~FileAttributeReadOnly);
            clearedReadOnly = true;
        }

        using (var handle = CreateFileW(
            extPath,
            GenericWrite,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero))
        {
            if (handle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                if (clearedReadOnly)
                    SetFileAttributesW(extPath, attrs);
                ThrowWin32(err, $"Unable to open junction '{normalized}' for deletion.");
            }

            Span<byte> header = stackalloc byte[8];
            MemoryMarshal.Write(header[..4], IoReparseTagMountPoint);
            MemoryMarshal.Write(header.Slice(4, 2), (ushort)0);
            MemoryMarshal.Write(header.Slice(6, 2), (ushort)0);

            fixed (byte* ptr = header)
            {
                if (!DeviceIoControl(
                        handle,
                        FsctlDeleteReparsePoint,
                        (IntPtr)ptr,
                        8,
                        IntPtr.Zero,
                        0,
                        out _,
                        IntPtr.Zero))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (clearedReadOnly)
                        SetFileAttributesW(extPath, attrs);
                    if (err == ErrorNotAReparsePoint)
                        throw new IOException($"Path is not a directory junction: {normalized}");
                    ThrowWin32(err, $"FSCTL_DELETE_REPARSE_POINT failed for '{normalized}'.");
                }
            }
        }

        if (!FastFileOperations.TryDeleteEmptyDirectoryFast(extPath, 0, out var removeErr))
            ThrowWin32(removeErr, $"Unable to remove empty junction entry '{normalized}'.");
    }

    private static SafeFileHandle? OpenReparseHandleForRead(string extPath, out int win32Error)
    {
        // FILE_READ_ATTRIBUTES works even on restricted directories without requiring directory list permissions.
        var handle = CreateFileW(
            extPath,
            FileReadAttributes,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero
        );
        if (!handle.IsInvalid)
        {
            win32Error = 0;
            return handle;
        }

        win32Error = Marshal.GetLastWin32Error();
        handle.Dispose();

        if (win32Error == ErrorAccessDenied)
        {
            handle = CreateFileW(
                extPath,
                GenericRead,
                FileShareAll,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero
            );
            if (!handle.IsInvalid)
            {
                win32Error = 0;
                return handle;
            }
            win32Error = Marshal.GetLastWin32Error();
            handle.Dispose();
        }

        return null;
    }

    private static string? ExtractUtf16(byte[] buffer, int baseOffset, int offset, int length, int totalAvailable)
    {
        if (length <= 0)
            return null;
        var start = baseOffset + offset;
        if (start < baseOffset || start + length > totalAvailable)
            return null;
        return Encoding.Unicode.GetString(buffer, start, length);
    }

    private static void ThrowWin32(int win32Error, string context)
    {
        var hr = win32Error <= 0 ? win32Error : unchecked((int)(0x80070000 | ((uint)win32Error & 0xFFFF)));
        var win32Message = new Win32Exception(win32Error).Message;
        throw new IOException($"{context} {win32Message} (0x{hr:X8})", hr);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped
    );

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryW(string lpPathName, IntPtr lpSecurityAttributes);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string lpFileName);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileAttributesW(string lpFileName, uint dwFileAttributes);
}
