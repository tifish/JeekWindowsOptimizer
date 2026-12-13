using System.Text.Json.Nodes;
using Avalonia.Threading;
using JeekTools.Agents;
using JeekTools.Agents.Windows.Terminal;

namespace JeekWindowsOptimizer.Views;

internal sealed class AiSessionProbe(string id = "echo") : IAgentProvider, IAgentLauncher
{
    public AgentDescriptor Descriptor { get; } = new(id, id,
        [new("cli", "CLI", AgentSurface.Terminal, [AgentLaunchMode.EmbeddedTerminal, AgentLaunchMode.ExternalTerminal,
            AgentLaunchMode.Desktop, AgentLaunchMode.Ide], new())]);
    internal bool Installed { get; set; } = true;
    internal List<AgentLaunchMode> Launches { get; } = [];

    public Task<IReadOnlyList<AgentProviderInfo>> ProbeAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AgentProviderInfo>>([new(Descriptor, Descriptor.Surfaces[0], Installed ? AgentAvailability.Installed : AgentAvailability.Missing)]);

    public AgentLaunchPlan Plan(AgentLaunchRequest request, AgentProviderInfo provider) => new(request, provider);
    public Task<AgentLaunchResult> LaunchAsync(AgentLaunchPlan plan, CancellationToken cancellationToken)
    {
        Launches.Add(plan.Request.LaunchMode);
        return Task.FromResult(plan.Request.LaunchMode == AgentLaunchMode.EmbeddedTerminal
            ? new AgentLaunchResult(AgentLaunchStatus.TerminalCreated, new Echo())
            : new AgentLaunchResult(AgentLaunchStatus.ExternalOpened));
    }

    private sealed class Echo : IAgentTerminalSession
    {
        public event Action<byte[]>? DataReceived;
        public event Action<int>? Exited;
        public bool Disposed { get; private set; }
        public bool Resized { get; private set; }
        public void Write(byte[] data)
        {
            DataReceived?.Invoke(data[..1]);
            DataReceived?.Invoke(data[1..]);
        }
        public void Resize(int columns, int rows) => Resized = columns > 0 && rows > 0;
        public string GetRecentOutput(int maxChars = 1200) => "";
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Exited?.Invoke(0);
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<bool> CheckConPtyAsync()
    {
        await using var session = ConPtySession.Start(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/d", "/q"], 100, 25);
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Exited += code => exited.TrySetResult(code);
        // Expansion makes the expected output distinct from echoed input.
        session.Write("set JEEK_TEST=ready\recho jeek-%JEEK_TEST%\rexit 17\r"u8.ToArray());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            if (await exited.Task.WaitAsync(timeout.Token) != 17) return false;
            while (!session.GetRecentOutput().Contains("jeek-ready", StringComparison.Ordinal))
                await Task.Delay(25, timeout.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
    }

    internal static async Task<JsonObject> RunAsync()
    {
        var provider = new AiSessionProbe();
        await using var controller = new AgentSessionController(new(new([provider]), provider));
        var terminal = new AgentTerminalControl();
        controller.Stopped += (_, _, _) => terminal.Disconnect();
        async Task<Echo> Start(string input)
        {
            var result = await controller.StartAsync(new("echo", AgentLaunchMode.EmbeddedTerminal, ""));
            var session = (Echo)result.Session!;
            terminal.Connect(session);
            terminal.Send(input);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            return session;
        }
        var first = await Start("中文-one");
        var io = terminal.Contains("中文-one");
        var second = await Start("second");
        var switched = first.Disposed && terminal.Contains("second") && !terminal.Contains("中文-one");
        await controller.StopAsync();
        var stopped = !controller.IsRunning && controller.Session == null && second.Disposed;
        var conPty = await Task.Run(CheckConPtyAsync);
        return new() { ["pass"] = io && switched && stopped && second.Resized && conPty, ["conPty"] = conPty, ["io"] = io,
            ["switched"] = switched, ["stopped"] = stopped, ["resized"] = second.Resized };
    }
}
