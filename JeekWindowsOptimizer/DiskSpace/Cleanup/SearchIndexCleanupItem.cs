using System.ComponentModel;
using System.ServiceProcess;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed class SearchIndexCleanupItem : DiskSpaceCleanupItem
{
    internal const string ServiceName = "WSearch";

    public override string NameKey => "SearchIndexCleanupName";
    public override string DescriptionKey => "SearchIndexCleanupDescription";
    protected override bool DefaultChecked => false;
    protected override bool TracksFreedBytesDuringClean => true;
    protected override bool? AutoCheckAfterScan =>
        _scannedStartMode == WindowsService.StartMode.Disabled ? true : null;

    public override string? CleanupConfirmNote =>
        _serviceRunning ? Localizer.Get("SearchIndexRebuildConfirmNote") : null;

    private readonly string _indexPath;
    private readonly Func<WindowsService.StartMode?> _readStartMode;
    private readonly Func<bool> _isServiceRunning;
    private readonly Func<string, CancellationToken, Task<long>> _cleanAsync;
    private WindowsService.StartMode? _scannedStartMode;
    private bool _scannedServiceRunning;
    private bool _serviceRunning;

    public SearchIndexCleanupItem()
        : this(
            DefaultIndexPath,
            ReadSearchServiceStartMode,
            IsSearchServiceRunning,
            (path, token) => ServiceCacheCleanup.CleanAsync([ServiceName], [path], token)
        )
    { }

    internal SearchIndexCleanupItem(
        string indexPath,
        Func<WindowsService.StartMode?> readStartMode,
        Func<bool> isServiceRunning,
        Func<string, CancellationToken, Task<long>> cleanAsync
    )
    {
        _indexPath = indexPath;
        _readStartMode = readStartMode;
        _isServiceRunning = isServiceRunning;
        _cleanAsync = cleanAsync;
    }

    internal static string DefaultIndexPath =>
        Path.Join(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft",
            "Search",
            "Data",
            "Applications",
            "Windows"
        );

    private static WindowsService.StartMode? ReadSearchServiceStartMode()
    {
        try
        {
            return new WindowsService(ServiceName).GetStartMode();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSearchServiceRunning()
    {
        try
        {
            using var service = new ServiceController(ServiceName);
            return service.Status == ServiceControllerStatus.Running;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        _scannedStartMode = _readStartMode();
        _scannedServiceRunning = _isServiceRunning();
        return Task.FromResult(FileSystemCleaner.GetDirectorySize(_indexPath, cancellationToken));
    }

    protected override void OnScanCompletedOnUi()
    {
        _serviceRunning = _scannedServiceRunning;
        OnPropertyChanged(nameof(CleanupConfirmNote));
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        return await _cleanAsync(_indexPath, cancellationToken) >= 0;
    }
}
