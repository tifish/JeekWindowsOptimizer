namespace JeekWindowsOptimizer;

public class RecycleBinCleanupItem : DiskSpaceCleanupItem
{
    public override string NameKey => "RecycleBinCleanupName";
    public override string DescriptionKey => "RecycleBinCleanupDescription";

    protected override Task<long> ScanCore(CancellationToken cancellationToken)
    {
        return Task.FromResult(RecycleBin.GetSize());
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        var initial = RecycleBin.GetSize();
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pollTask = initial > 0 ? PollProgressAsync(initial, pollCts.Token) : Task.CompletedTask;
        try
        {
            return await Task.Run(() => RecycleBin.Empty(), cancellationToken);
        }
        finally
        {
            await pollCts.CancelAsync();
            try { await pollTask; }
            catch (OperationCanceledException) { }
        }
    }

    private static async Task PollProgressAsync(long initialBytes, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(500, token);
            var remaining = RecycleBin.GetSize();
            var freed = Math.Max(0, initialBytes - remaining);
            if (freed > 0)
                CleanupProgress.SetByteProgress(freed, initialBytes);
        }
    }
}
