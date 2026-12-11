using System.Collections.Concurrent;

namespace JeekWindowsOptimizer.Startup;

/// <summary>
///     Collects the places a startup scan could not read, so the tab can say the list may be
///     incomplete and why, instead of the failure only reaching the log. Scoped with an
///     <see cref="AsyncLocal{T}" />: scanners run on worker tasks, which inherit the scope of the
///     scan that started them, and a verification scan never mixes into a full one.
/// </summary>
public static class StartupScanIssues
{
    private static readonly AsyncLocal<ConcurrentQueue<string>?> Current = new();

    public sealed class Scope : IDisposable
    {
        private readonly ConcurrentQueue<string>? _previous;
        private readonly ConcurrentQueue<string> _issues = new();

        internal Scope()
        {
            _previous = Current.Value;
            Current.Value = _issues;
        }

        public List<string> Issues => [.. _issues];

        public void Dispose() => Current.Value = _previous;
    }

    public static Scope Collect() => new();

    public static void Report(string where, Exception ex) => Report(where, ErrorInfo.Describe(ex));

    public static void Report(string where, string error) => Current.Value?.Enqueue($"{where}: {error}");
}
