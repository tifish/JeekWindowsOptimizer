using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using JeekWindowsOptimizer.Mcp;

[assembly: SupportedOSPlatform("windows")]

// JeekWindowsOptimizer MCP stdio adapter.
//
// An agent launches this executable as an ordinary stdio MCP server; it forwards JSON-RPC
// to the running app over a named pipe. Nothing here knows about ports, so the client
// config a user puts in their project never goes stale:
//
//   { "command": "%LocalAppData%\\JeekWindowsOptimizer\\Mcp\\JeekWindowsOptimizerMcp.exe",
//     "args": ["--surface", "product"] }
//
// The stable per-user install is the agent entrypoint (so builds can overwrite bin\ without
// fighting a running MCP process). It reads the app path and pipe names from HKCU; Release is
// the default route. Debug worktrees pass --instance <id> or --app <worktree\bin\app.exe> so
// parallel instances stay separate. A side-by-side copy next to the app remains supported for
// packaging and first-run install into the fixed path.

var options = AdapterOptions.Parse(args);

using var stdin = new StreamReader(Console.OpenStandardInput(), AdapterText.Utf8);
await using var stdout = new StreamWriter(Console.OpenStandardOutput(), AdapterText.Utf8) { AutoFlush = true };

using var connection = new PipeConnection(options);
using var stdoutLock = new SemaphoreSlim(1, 1);
var inFlight = new ConcurrentDictionary<long, Task>();
var nextTaskId = 0L;

async Task WriteResponseAsync(JsonNode response)
{
    var json = response.ToJsonString();
    await stdoutLock.WaitAsync().ConfigureAwait(false);
    try
    {
        await stdout.WriteLineAsync(json).ConfigureAwait(false);
    }
    finally
    {
        stdoutLock.Release();
    }
}

async Task ProcessMessageAsync(JsonNode? message)
{
    JsonNode? response;
    if (message is JsonArray { Count: > 0 } batch)
    {
        var replies = new JsonArray();
        foreach (var entry in batch)
            if (await HandleAsync(entry).ConfigureAwait(false) is { } reply)
                replies.Add(reply);
        response = replies.Count > 0 ? replies : null;
    }
    else
        response = await HandleAsync(message).ConfigureAwait(false);

    if (response is not null)
        await WriteResponseAsync(response).ConfigureAwait(false);
}

while (await stdin.ReadLineAsync().ConfigureAwait(false) is { } line)
{
    if (string.IsNullOrWhiteSpace(line))
        continue;

    JsonNode? message;
    try
    {
        message = JsonNode.Parse(line);
    }
    catch (Exception ex)
    {
        await WriteResponseAsync(
            AdapterText.RpcError(null, -32700, $"Parse error: {ex.Message}")).ConfigureAwait(false);
        continue;
    }

    // Complete handshake synchronously so subsequent pipelined messages see the initialized state;
    // dispatch other requests/notifications concurrently so notifications/cancelled is never blocked
    // behind a long-running tool call.
    if (message is JsonObject obj && obj["method"]?.GetValue<string>() == "initialize")
    {
        await ProcessMessageAsync(message).ConfigureAwait(false);
        continue;
    }

    var taskId = Interlocked.Increment(ref nextTaskId);
    var task = Task.Run(() => ProcessMessageAsync(message));
    inFlight[taskId] = task;
    _ = task.ContinueWith(
        _ => inFlight.TryRemove(taskId, out var _),
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
}

if (!inFlight.IsEmpty)
    await Task.WhenAll(inFlight.Values).ConfigureAwait(false);

async Task<JsonNode?> HandleAsync(JsonNode? message)
{
    if (message is not JsonObject envelope || envelope["method"] is not JsonValue methodValue
        || !methodValue.TryGetValue<string>(out var method))
        return AdapterText.RpcError(null, -32600, "Invalid request");
    var id = envelope["id"]?.DeepClone();
    if (id is not null && method.StartsWith("notifications/", StringComparison.Ordinal))
        return AdapterText.RpcError(id, -32600, "A notification cannot have an id.");

    // Only a real tool call is worth starting the GUI for: MCP clients open stdio servers
    // when a session begins, and popping a window on every session start would be rude.
    var mayLaunch = options.AutoLaunch && method == "tools/call";

    try
    {
        return await connection
            .SendAsync(envelope, method, id is not null, mayLaunch)
            .ConfigureAwait(false);
    }
    catch (Exception ex)
    {
        var requestedVersion = method == "initialize"
            ? envelope["params"]?["protocolVersion"]?.GetValue<string>()
            : null;
        return id is null ? null : OfflineResponse(method, id, ex.Message, requestedVersion);
    }
}

// The app is unreachable. Keep the session usable instead of failing the handshake: the
// client stays connected, and only real tool calls report why nothing happened.
JsonNode OfflineResponse(string? method, JsonNode? id, string reason, string? requestedVersion) => method switch
{
    "initialize" => AdapterText.RpcResult(id, new JsonObject
    {
        ["protocolVersion"] = AdapterText.NegotiateProtocolVersion(requestedVersion),
        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        ["serverInfo"] = new JsonObject
        {
            ["name"] = options.ServerName,
            ["title"] = "JeekWindowsOptimizer MCP Server",
            ["version"] = "1",
        },
    }),
    "ping" => AdapterText.RpcResult(id, new JsonObject()),
    "tools/list" => AdapterText.RpcResult(id, new JsonObject { ["tools"] = DebugMcpContract.BuildToolList() }),
    "tools/call" => AdapterText.RpcResult(id, new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = $"JeekWindowsOptimizer is not reachable on {options.DescribePipes()}. "
                       + $"Check the operation's state before retrying. Details: {reason}",
        }),
        ["isError"] = true,
    }),
    _ => AdapterText.RpcError(id, -32601, $"Method not available while JeekWindowsOptimizer is closed: {method}"),
};

/// <summary>JSON-RPC helpers and the encoding shared by both ends of the adapter.</summary>
internal static class AdapterText
{
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> KnownProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18",
        "2025-11-25",
    };

    internal static string NegotiateProtocolVersion(string? requested) =>
        requested is not null && KnownProtocolVersions.Contains(requested) ? requested : "2025-06-18";

    internal static JsonObject RpcResult(JsonNode? id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    internal static JsonObject RpcError(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
}

/// <summary>Command line of the adapter.</summary>
internal sealed record AdapterOptions(
    IReadOnlyList<string> PipeNames,
    string Surface,
    bool AutoLaunch,
    string AppPath)
{
    public string ServerName => "jeek-windows-optimizer";

    public string DescribePipes() =>
        string.Join(" or ", PipeNames.Select(name => $@"\\.\pipe\{name}"));

    public static AdapterOptions Parse(string[] args)
    {
        var surface = "product";
        string? pipe = null;
        string? instance = null;
        string? appPath = null;
        bool? launch = null;

        for (var i = 0; i < args.Length; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--surface" when value is not null:
                    surface = value;
                    i++;
                    break;
                case "--pipe" when value is not null:
                    pipe = value;
                    i++;
                    break;
                case "--instance" when value is not null:
                    instance = value;
                    i++;
                    break;
                case "--app" when value is not null:
                    appPath = value;
                    i++;
                    break;
                case "--launch":
                    launch = true;
                    break;
                case "--no-launch":
                    launch = false;
                    break;
            }
        }

        var baseDirectory = AppContext.BaseDirectory;
        var sideBySideAppPath = Path.Combine(baseDirectory, "JeekWindowsOptimizer.exe");
        if (!File.Exists(sideBySideAppPath))
        {
            var parentDirectory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)));
            if (!string.IsNullOrEmpty(parentDirectory))
            {
                var parentAppPath = Path.Combine(parentDirectory, "JeekWindowsOptimizer.exe");
                if (File.Exists(parentAppPath))
                    sideBySideAppPath = parentAppPath;
            }
        }
        var isSideBySide = File.Exists(sideBySideAppPath);
        var sideBySideDirectory = Path.GetDirectoryName(sideBySideAppPath) ?? baseDirectory;

        // Explicit --app pins a worktree/install even when this process is the fixed per-user
        // adapter (not side-by-side). Instance id is always derived from the app directory.
        string? appDirectory = null;
        if (appPath is { Length: > 0 })
        {
            appPath = Path.GetFullPath(appPath);
            appDirectory = Path.GetDirectoryName(appPath);
        }

        var isDebugSurface = surface.Equals("debug", StringComparison.OrdinalIgnoreCase);
        var routeInstance = instance
                            ?? (appDirectory is { Length: > 0 }
                                ? McpPipeNames.InstanceId(appDirectory)
                                : null)
                            ?? (isSideBySide ? McpPipeNames.InstanceId(sideBySideDirectory) : "release");

        McpRegisteredInstance? registered = null;
        if (!isSideBySide)
        {
            if (McpAdapterRegistry.TryReadInstance(routeInstance, out var resolved))
            {
                registered = resolved;
            }
            else if (!isDebugSurface
                     && instance is null
                     && appPath is { Length: > 0 }
                     && McpAdapterRegistry.TryReadInstance("release", out var releaseEntry)
                     && string.Equals(releaseEntry.AppPath, appPath, StringComparison.OrdinalIgnoreCase))
            {
                registered = releaseEntry;
            }
        }

        appPath ??= registered?.AppPath ?? sideBySideAppPath;

        // A fixed adapter uses the exact registered pipe. A side-by-side or product --app route
        // can try both the directory-derived Debug pipe and the bare Release pipe, while Debug
        // surface and explicit --instance routes stay strict so offline worktrees never hit Release.
        List<string> pipes;
        if (pipe is { Length: > 0 })
        {
            pipes = [pipe];
        }
        else if (registered is not null)
        {
            pipes =
            [
                registered.PipeName.Length > 0
                    ? registered.PipeName
                    : McpPipeNames.Resolve(routeInstance),
            ];
        }
        else
        {
            var derived = McpPipeNames.Resolve(routeInstance);
            var bare = McpPipeNames.PipeBase;
            var strictRoute = isDebugSurface || instance is not null || (!isSideBySide && appDirectory is null);
            pipes = derived == bare || strictRoute ? [derived] : [derived, bare];
        }

        // Debug worktrees are driven by a developer who already has the app open; only the
        // product surface starts it on demand.
        launch ??= !isDebugSurface;

        return new AdapterOptions(pipes, surface, launch.Value, appPath);
    }
}

/// <summary>Lazily connected, self-healing, concurrency-safe named pipe client.</summary>
internal sealed class PipeConnection(AdapterOptions options) : IDisposable
{
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new(StringComparer.Ordinal);
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readCts;

    /// <summary>
    /// Forwards one message and returns the matching response object, or null when the
    /// message was a notification. After a broken pipe the next request reconnects.
    /// </summary>
    public async Task<JsonObject?> SendAsync(JsonObject message, string method, bool expectsResponse, bool mayLaunch)
    {
        // A cancellation notification only applies to an active connection; never open/launch a pipe for it.
        if (!expectsResponse && method == "notifications/cancelled")
        {
            await TryWriteNotificationIfConnectedAsync(message.ToJsonString()).ConfigureAwait(false);
            return null;
        }

        var payload = message.ToJsonString();
        var idKey = expectsResponse
            ? (message["id"]?.ToJsonString() ?? throw new InvalidOperationException("Request is missing an id."))
            : null;
        var tcs = expectsResponse
            ? new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;

        var (pipe, writer) = await ConnectAsync(mayLaunch).ConfigureAwait(false);

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_pipe, pipe) || !pipe.IsConnected)
                    throw new IOException("The app closed the pipe before the request was sent.");
                if (idKey is not null && tcs is not null)
                    _pending[idKey] = tcs;
            }

            await writer.WriteLineAsync(payload).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (idKey is not null)
                _pending.TryRemove(idKey, out _);
            Reset(ex);
            throw;
        }
        finally
        {
            _writeLock.Release();
        }

        if (tcs is null)
            return null;

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task TryWriteNotificationIfConnectedAsync(string payload)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            StreamWriter? writer;
            lock (_stateLock)
                writer = _pipe?.IsConnected == true ? _writer : null;

            if (writer is not null)
                await writer.WriteLineAsync(payload).ConfigureAwait(false);
        }
        catch
        {
            // Pipe is closing or broken; nothing to cancel remotely.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task<(NamedPipeClientStream Pipe, StreamWriter Writer)> ConnectAsync(bool mayLaunch)
    {
        lock (_stateLock)
        {
            if (_pipe is { IsConnected: true } existingPipe && _writer is { } existingWriter)
                return (existingPipe, existingWriter);
        }

        await _connectLock.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_pipe is { IsConnected: true } existingPipe && _writer is { } existingWriter)
                    return (existingPipe, existingWriter);
            }

            Reset();

            try
            {
                await OpenAsync(500).ConfigureAwait(false);
            }
            catch (Exception) when (mayLaunch)
            {
                LaunchApp();
                // The GUI has to start and register the pipe.
                await OpenAsync(30000).ConfigureAwait(false);
            }

            lock (_stateLock)
                return (_pipe!, _writer!);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task OpenAsync(int timeoutMilliseconds)
    {
        Exception? lastError = null;
        var deadline = Environment.TickCount64 + timeoutMilliseconds;

        while (true)
        {
            foreach (var name in options.PipeNames)
            {
                var remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0)
                    break;

                var attemptTimeout = options.PipeNames.Count == 1
                    ? remaining
                    : Math.Clamp(remaining, 1, 250);

                var pipe = new NamedPipeClientStream(
                    ".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(attemptTimeout).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    continue;
                }

                var reader = new StreamReader(pipe, AdapterText.Utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                var writer = new StreamWriter(pipe, AdapterText.Utf8, leaveOpen: true) { AutoFlush = true };
                var readCts = new CancellationTokenSource();

                lock (_stateLock)
                {
                    _pipe = pipe;
                    _reader = reader;
                    _writer = writer;
                    _readCts = readCts;
                }

                _ = Task.Run(() => ReadLoopAsync(pipe, reader, readCts.Token));
                return;
            }

            if (Environment.TickCount64 >= deadline)
                break;
        }

        throw lastError ?? new IOException($"Could not connect to {options.DescribePipes()}.");
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, StreamReader reader, CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested
                   && await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0 || JsonNode.Parse(line) is not JsonObject reply)
                    continue;

                if (reply["id"]?.ToJsonString() is { } key && _pending.TryRemove(key, out var tcs))
                    tcs.TrySetResult(reply);
            }

            failure = new IOException("The app closed the pipe before replying.");
        }
        catch (OperationCanceledException)
        {
            failure = new IOException("The pipe connection was closed.");
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            var isCurrent = false;
            lock (_stateLock)
                isCurrent = ReferenceEquals(_pipe, pipe);

            if (isCurrent)
                Reset(failure);
        }
    }

    private void LaunchApp()
    {
        if (!File.Exists(options.AppPath))
            throw new FileNotFoundException("JeekWindowsOptimizer executable not found.", options.AppPath);

        using var _ = Process.Start(new ProcessStartInfo
        {
            FileName = options.AppPath,
            WorkingDirectory = Path.GetDirectoryName(options.AppPath) ?? Environment.CurrentDirectory,
            UseShellExecute = true,
        });
    }

    private void Reset(Exception? failure = null)
    {
        NamedPipeClientStream? pipe;
        StreamReader? reader;
        StreamWriter? writer;
        CancellationTokenSource? readCts;

        lock (_stateLock)
        {
            pipe = _pipe;
            reader = _reader;
            writer = _writer;
            readCts = _readCts;
            _pipe = null;
            _reader = null;
            _writer = null;
            _readCts = null;
        }

        try { readCts?.Cancel(); } catch { /* torn down */ }
        try { reader?.Dispose(); } catch { /* torn down */ }
        try { writer?.Dispose(); } catch { /* torn down */ }
        try { pipe?.Dispose(); } catch { /* torn down */ }
        try { readCts?.Dispose(); } catch { /* torn down */ }

        var error = failure ?? new IOException("The app closed the pipe before replying.");
        foreach (var key in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(key, out var tcs))
                tcs.TrySetException(error);
        }
    }

    public void Dispose()
    {
        Reset();
        _connectLock.Dispose();
        _writeLock.Dispose();
    }
}
