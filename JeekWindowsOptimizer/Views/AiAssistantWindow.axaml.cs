using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Jeek.Avalonia.Localization;

namespace JeekWindowsOptimizer.Views;

internal partial class AiAssistantWindow : Window
{
    private readonly AiAssistantViewModel _model;
    private readonly Func<AiItemContext?> _current;
    private readonly Func<Task<bool>> _locate;
    private readonly Action _clear;
    private readonly Action _settings;
    private readonly Func<Task> _restart;
    private bool _shutdown;

    internal AiAssistantWindow(AiAssistantViewModel model, Func<AiItemContext?> current, Func<Task<bool>> locate, Action clear,
        Action settings, Func<Task> restart)
    {
        InitializeComponent();
        DataContext = _model = model;
        _current = current;
        _locate = locate;
        _clear = clear;
        _settings = settings;
        _restart = restart;
        Terminal.FontSize = model.FontSize;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.FontSize)) Terminal.FontSize = model.FontSize;
        };
        model.SessionStopped += () =>
        {
            if (Dispatcher.UIThread.CheckAccess()) Terminal.Disconnect();
            else Dispatcher.UIThread.Post(() => { if (model.Controller.Session == null) Terminal.Disconnect(); });
        };
        Activated += (_, _) => model.UpdateContext(current());
        Closing += (_, e) =>
        {
            if (_shutdown) return;
            e.Cancel = true;
            _ = HideAssistantAsync();
        };
    }

    internal async Task HideAssistantAsync()
    {
        Hide();
        if (!_model.KeepSession) await _model.StopAsync();
    }

    internal void Shutdown()
    {
        _shutdown = true;
        Terminal.Disconnect();
        Close();
    }

    private async void Start(object? sender, RoutedEventArgs e) => await _restart();
    private void Settings(object? sender, RoutedEventArgs e) => _settings();

    internal async Task EnsureSessionAsync(bool restart)
    {
        if (restart || !_model.CanReuse) await _model.StartAsync(Terminal);
        if (_model.Running) Terminal.Focus();
    }
    private async void Stop(object? sender, RoutedEventArgs e) => await _model.StopAsync();
    private void Clear(object? sender, RoutedEventArgs e) => _clear();
    private async void Locate(object? sender, RoutedEventArgs e)
    {
        if (!await _locate()) _model.Error = Localizer.Get("AiGone");
    }
    private void Details(object? sender, RoutedEventArgs e)
    {
        var context = _current()?.Snapshot();
        DetailText.Text = context == null ? Localizer.Get("AiGone") :
            string.Join("\n", context.Where(p => p.Value != null).Select(p => $"{p.Key}   {p.Value}"));
    }

    private void Send(object? sender, RoutedEventArgs e)
    {
        if (!_model.CanSend || _model.Busy || string.IsNullOrWhiteSpace(_model.Draft)) return;
        Terminal.Focus();
        Terminal.Send(_model.Draft.ReplaceLineEndings(" ") + "\r");
    }

    private async void Copy(object? sender, RoutedEventArgs e)
    {
        try { if (Clipboard != null) await Clipboard.SetTextAsync(_model.Draft); }
        catch (Exception ex) { _model.Error = ex.Message; }
    }
}
