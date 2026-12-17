using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;

namespace JeekWindowsOptimizer;

public sealed class DockerBuildCacheCleanupItem : DiskSpaceCleanupItem
{
    private const string DockerPipeName = "docker_engine";
    private const int ConnectTimeoutMs = 2_000;

    public override string GroupNameKey => DeveloperCacheCleanupItem.DeveloperGroup;
    public override string NameKey => "DockerBuildCacheCleanupName";
    public override string DescriptionKey => "DockerBuildCacheCleanupDescription";
    protected override bool DefaultChecked => false;
    protected override bool IsDiscoveredAfterScan => _discovered;

    private readonly Func<CancellationToken, Task<string?>> _queryDfJsonAsync;
    private readonly Func<CancellationToken, Task> _pruneBuildCacheAsync;
    private bool _discovered;

    public DockerBuildCacheCleanupItem()
        : this(QueryDockerBuildCacheDfAsync, PruneDockerBuildCacheAsync)
    { }

    internal DockerBuildCacheCleanupItem(
        Func<CancellationToken, Task<string?>> queryDfJsonAsync,
        Func<CancellationToken, Task> pruneBuildCacheAsync
    )
    {
        _queryDfJsonAsync = queryDfJsonAsync;
        _pruneBuildCacheAsync = pruneBuildCacheAsync;
        SetAvailable(false);
    }

    internal static long ParseBuildCacheReclaimableBytes(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return 0;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return 0;

        if (!doc.RootElement.TryGetProperty("BuildCache", out var buildCache)
            || buildCache.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        long total = 0;
        foreach (var entry in buildCache.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            if (entry.TryGetProperty("InUse", out var inUseProp)
                && inUseProp.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            if (entry.TryGetProperty("Size", out var sizeProp)
                && sizeProp.TryGetInt64(out var size)
                && size > 0)
            {
                total = checked(total + size);
            }
        }

        return total;
    }

    private static HttpClient CreateDockerPipeHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, token) =>
            {
                var pipe = new NamedPipeClientStream(
                    ".",
                    DockerPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous
                );
                try
                {
                    await pipe.ConnectAsync(ConnectTimeoutMs, token);
                    return pipe;
                }
                catch
                {
                    await pipe.DisposeAsync();
                    throw;
                }
            },
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost/"),
            Timeout = TimeSpan.FromMinutes(10),
        };
    }

    private static async Task<string?> QueryDockerBuildCacheDfAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = CreateDockerPipeHttpClient();
            using var response = await client.GetAsync("system/df?type=build-cache", cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task PruneDockerBuildCacheAsync(CancellationToken cancellationToken)
    {
        using var client = CreateDockerPipeHttpClient();
        using var response = await client.PostAsync("build/prune?all=true", content: null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new IOException($"Docker Engine build/prune failed ({(int)response.StatusCode}): {body.Trim()}");
        }
    }

    protected override async Task<long> ScanCore(CancellationToken cancellationToken)
    {
        var json = await _queryDfJsonAsync(cancellationToken);
        if (json is null)
        {
            _discovered = false;
            return 0;
        }

        _discovered = true;
        return ParseBuildCacheReclaimableBytes(json);
    }

    protected override async Task<bool> CleanCore(CancellationToken cancellationToken)
    {
        await _pruneBuildCacheAsync(cancellationToken);
        return true;
    }
}
