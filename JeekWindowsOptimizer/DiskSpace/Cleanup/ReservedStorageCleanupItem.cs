using System.Globalization;
using System.Text.RegularExpressions;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer;

public sealed partial class ReservedStorageCleanupItem : DiskSpaceCleanupItem
{
    public override string NameKey => "ReservedStorageCleanupName";
    public override string DescriptionKey => "ReservedStorageCleanupDescription";
    protected override bool DefaultChecked => false;
    public override bool RequiresCaution => true;
    public override string CleanupConfirmNote => Localizer.Get("ReservedStorageConfirmNote");
    protected override bool IsDiscoveredAfterScan => _discovered;

    private readonly Func<CancellationToken, Task<string>> _queryAsync;
    private readonly Func<CancellationToken, Task<string>> _disableAsync;
    private bool _discovered;

    public ReservedStorageCleanupItem()
        : this(
            token => CleanupCommand.Run("fsutil.exe", $"storagereserve query {DiskSpaceItemManager.SystemDriveLetter}:", token),
            token => CleanupCommand.Run("Dism.exe", "/Online /Set-ReservedStorageState /State:Disabled", token)
        )
    { }

    internal ReservedStorageCleanupItem(
        Func<CancellationToken, Task<string>> queryAsync,
        Func<CancellationToken, Task<string>> disableAsync
    )
    {
        _queryAsync = queryAsync;
        _disableAsync = disableAsync;
        SetAvailable(false);
    }

    [GeneratedRegex(@"0x([0-9a-fA-F]+)\s+\(", RegexOptions.CultureInvariant)]
    private static partial Regex HexSizePattern();

    /// <summary>
    ///     Parses <c>fsutil storagereserve query &lt;drive&gt;:</c> output independent of UI language.
    ///     Lines carrying "(N MB)" after a hex byte count appear in (Guarantee, Used) pairs.
    ///     Reclaimable space is sum(max(0, Guarantee - Used)); any Guarantee &gt; 0 marks Reserved Storage as active.
    /// </summary>
    internal static (long ReclaimableBytes, bool Discovered) ParseFsutilOutput(string output)
    {
        if (string.IsNullOrEmpty(output))
            return (0, false);

        var values = new List<ulong>();
        foreach (Match match in HexSizePattern().Matches(output))
        {
            if (ulong.TryParse(match.Groups[1].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed))
                values.Add(parsed);
        }

        long reclaimable = 0;
        var discovered = false;
        for (var i = 0; i + 1 < values.Count; i += 2)
        {
            var guarantee = values[i];
            var used = values[i + 1];
            if (guarantee > 0)
                discovered = true;
            if (guarantee > used)
            {
                var diff = guarantee - used;
                reclaimable = checked(reclaimable + (long)Math.Min(diff, (ulong)long.MaxValue));
            }
        }

        return (reclaimable, discovered);
    }

    protected override async Task<long> ScanCore(CancellationToken cancellationToken)
    {
        string output;
        try
        {
            output = await _queryAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _discovered = false;
            return 0;
        }

        var (reclaimable, discovered) = ParseFsutilOutput(output);
        _discovered = discovered;
        return reclaimable;
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        await _disableAsync(cancellationToken);
        return true;
    }
}
