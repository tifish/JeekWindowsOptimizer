using System.Diagnostics;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public sealed class DisableSystemDriveBitLockerItem : OptimizationItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<DisableSystemDriveBitLockerItem>();

    // Win32_EncryptableVolume.ConversionStatus values:
    // 0 = FullyDecrypted, 1 = FullyEncrypted, 2 = EncryptionInProgress,
    // 3 = DecryptionInProgress, 4 = EncryptionPaused, 5 = DecryptionPaused.
    internal const int StatusFullyDecrypted = 0;
    internal const int StatusFullyEncrypted = 1;
    internal const int StatusEncryptionInProgress = 2;
    internal const int StatusDecryptionInProgress = 3;
    internal const int StatusEncryptionPaused = 4;
    internal const int StatusDecryptionPaused = 5;

    private readonly Func<Task<int?>> _readStatusAsync;
    private readonly Func<Task<bool>> _startDecryptAsync;
    private readonly Action _openBitLockerControlPanel;

    public override string GroupNameKey => "Storage";
    public override string NameKey => "DisableSystemDriveBitLockerName";
    public override string DescriptionKey => "DisableSystemDriveBitLockerDescription";

    public DisableSystemDriveBitLockerItem()
        : this(ReadSystemDriveConversionStatusAsync, StartSystemDriveDecryptAsync, OpenBitLockerControlPanel)
    { }

    internal DisableSystemDriveBitLockerItem(
        Func<Task<int?>> readStatusAsync,
        Func<Task<bool>> startDecryptAsync,
        Action openBitLockerControlPanel
    )
    {
        Category = OptimizationItemCategory.Personal;
        _readStatusAsync = readStatusAsync;
        _startDecryptAsync = startDecryptAsync;
        _openBitLockerControlPanel = openBitLockerControlPanel;
    }

    internal static int? ParseConversionStatus(string output)
    {
        var trimmed = output?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || string.Equals(trimmed, "NOT_SUPPORTED", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "NOT_FOUND", StringComparison.OrdinalIgnoreCase))
        {
            return StatusFullyDecrypted;
        }

        return int.TryParse(trimmed, out var status) ? status : null;
    }

    internal static bool IsOptimizedStatus(int? conversionStatus) =>
        conversionStatus is StatusFullyDecrypted or StatusDecryptionInProgress;

    internal static string BuildQueryScript(string driveLetter)
    {
        var drive = driveLetter.Trim().TrimEnd('\\', ':') + ":";
        var quotedDrive = PowerShellRunner.QuoteSingle(drive);
        return
            "$ErrorActionPreference = 'Stop'; "
            + "try { "
            + "  $vol = Get-CimInstance -Namespace 'root\\CIMV2\\Security\\MicrosoftVolumeEncryption' "
            + "    -ClassName Win32_EncryptableVolume -Filter \"DriveLetter=" + quotedDrive + "\" -ErrorAction Stop "
            + "    | Select-Object -First 1; "
            + "  if ($null -eq $vol) { 'NOT_FOUND' } else { [int]$vol.ConversionStatus } "
            + "} catch { "
            + "  $msg = $_.Exception.Message; "
            + "  $fqid = $_.FullyQualifiedErrorId; "
            + "  if ($fqid -match 'InvalidNamespace|InvalidClass|NotFound|CimException' -or $msg -match 'Invalid namespace|Invalid class|0x8004100e|0x80041010') { "
            + "    'NOT_SUPPORTED' "
            + "  } else { "
            + "    throw "
            + "  } "
            + "}";
    }

    private static async Task<int?> ReadSystemDriveConversionStatusAsync()
    {
        try
        {
            var script = BuildQueryScript(DiskSpaceItemManager.SystemDriveLetter);
            var result = await PowerShellRunner.RunAsync(script, timeoutMs: 30_000);
            if (!result.Succeeded)
            {
                Log.ZLogWarning($"BitLocker CIM query failed (exit {result.ExitCode}): {result.StdErr.Trim()}");
                return StatusFullyDecrypted;
            }

            return ParseConversionStatus(result.StdOut);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to query system drive BitLocker status");
            return StatusFullyDecrypted;
        }
    }

    private static async Task<bool> StartSystemDriveDecryptAsync()
    {
        try
        {
            var drive = DiskSpaceItemManager.SystemDriveLetter + ":";
            var exe = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.System), "manage-bde.exe");
            using var process = Process.Start(new ProcessStartInfo(exe, $"-off {drive}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null)
                return false;

            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
            {
                Log.ZLogError($"manage-bde -off {drive} failed ({process.ExitCode}): {stdout.Trim()} {stderr.Trim()}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to start BitLocker decryption");
            return false;
        }
    }

    private static void OpenBitLockerControlPanel()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo("control.exe", "/name Microsoft.BitLockerDriveEncryption")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open BitLocker Control Panel");
        }
    }

    public override async Task Initialize()
    {
        var status = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            _readStatusAsync
        );
        IsOptimized = IsOptimizedStatus(status);
    }

    protected override async Task<bool> IsOptimizedChanging(bool value)
    {
        if (!value)
        {
            // Never auto-re-encrypt without recovery key backup; guide user to Control Panel instead.
            await OptimizationExecutionScheduler.RunAsync(
                OptimizationExecutionAffinity.Background,
                _openBitLockerControlPanel
            );
            return false;
        }

        return await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.ExclusiveBackground,
            _startDecryptAsync
        );
    }
}
