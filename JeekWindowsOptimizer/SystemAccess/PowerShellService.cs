using System.Diagnostics;
using System.Text;

namespace JeekWindowsOptimizer;

/// <summary>
/// AOT-safe external Windows PowerShell runner (<c>powershell.exe</c>).
/// Replaces the in-process <c>Microsoft.PowerShell.*</c> SDK (~50 MB of reflection-heavy assemblies)
/// with clean UTF-8 encoded subprocess invocations.
/// </summary>
public static class PowerShellRunner
{
    public readonly record struct Result(int ExitCode, string StdOut, string StdErr)
    {
        public bool Succeeded => ExitCode == 0;
    }

    private static readonly string PowerShellExePath = ResolvePowerShellPath();

    private static string ResolvePowerShellPath()
    {
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var full = Path.Combine(system32, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(full) ? full : "powershell.exe";
    }

    public static string QuoteSingle(string value) =>
        "'" + value.Replace("'", "''") + "'";

    public static Result Run(string script, int timeoutMs = 30_000) =>
        RunAsync(script, timeoutMs, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<Result> RunAsync(
        string script,
        int timeoutMs = 60_000,
        CancellationToken cancellationToken = default)
    {
        var wrapped =
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; "
            + "$OutputEncoding = [System.Text.Encoding]::UTF8; "
            + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));

        var psi = new ProcessStartInfo
        {
            FileName = PowerShellExePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start powershell.exe.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException($"powershell.exe timed out after {timeoutMs} ms.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new Result(process.ExitCode, stdout, stderr);
    }

    public static List<string> SplitLines(string text)
    {
        var list = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                list.Add(trimmed);
        }
        return list;
    }
}
