using System.Runtime.InteropServices;
using System.Security.Principal;
using Jeek.Avalonia.Localization;
using JeekTools;

namespace JeekWindowsOptimizer;

/// <summary>
///     Formats failures for the UI. The aim is that a screenshot of the window is enough to
///     diagnose a problem: exception type, HRESULT, the path or key involved, who the process ran
///     as, the version and where the log is.
/// </summary>
public static partial class ErrorInfo
{
    /// <summary><c>UnauthorizedAccessException 0x80070005: Access to the registry key ... is denied.</c></summary>
    public static string Describe(Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } aggregate)
            ex = aggregate.InnerExceptions[0];

        var text = $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message.Trim()}";
        if (ex.InnerException is { } inner && inner.Message != ex.Message)
            text += $" ({inner.GetType().Name} 0x{inner.HResult:X8}: {inner.Message.Trim()})";
        return text;
    }

    /// <summary>The account this process runs as, e.g. <c>PC\alice</c>.</summary>
    public static string ProcessUser { get; } = ReadProcessUser();

    public static bool IsElevated { get; } = SafeIsElevated();

    /// <summary>
    ///     The user logged on to this window session. Differs from <see cref="ProcessUser" /> when the
    ///     app was elevated with another administrator's credentials; HKCU and AppData then belong to
    ///     that other account, so per-user changes do not reach the person at the keyboard.
    /// </summary>
    public static string? SessionUser { get; } = ReadSessionUser();

    public static bool RunsAsAnotherUser =>
        SessionUser is { Length: > 0 } session
        && !string.Equals(session, ProcessUser, StringComparison.OrdinalIgnoreCase);

    /// <summary>One line: version, account, elevation, machine and the current log file.</summary>
    public static string ContextLine() =>
        string.Format(
            Localizer.Get("ErrorContextLine"),
            AutoUpdate.DisplayVersion,
            ProcessUser + (IsElevated ? Localizer.Get("ErrorContextElevated") : ""),
            Environment.MachineName,
            LogManager.CurrentRollingLogFile
        );

    private static string ReadProcessUser()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }
        catch
        {
            return $"{Environment.UserDomainName}\\{Environment.UserName}";
        }
    }

    private static bool SafeIsElevated()
    {
        try
        {
            return Admin.IsElevated();
        }
        catch
        {
            return false;
        }
    }

    private const int CurrentSession = -1;
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    private static string? ReadSessionUser()
    {
        try
        {
            var user = QuerySession(WtsUserName);
            if (string.IsNullOrEmpty(user))
                return null;
            var domain = QuerySession(WtsDomainName);
            return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
        }
        catch
        {
            return null;
        }
    }

    private static string? QuerySession(int infoClass)
    {
        if (!WTSQuerySessionInformation(0, CurrentSession, infoClass, out var buffer, out _))
            return null;
        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformation(
        nint server,
        int sessionId,
        int infoClass,
        out nint buffer,
        out int bytesReturned
    );

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);
}
