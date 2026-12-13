using System.Text;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using JeekTools.Agents;
using SvcSystems.UI.Terminal;

namespace JeekWindowsOptimizer.Views;

internal sealed class AgentTerminalControl : TerminalControl
{
    private readonly TerminalControlModel _model = new(new TerminalOptions
        { Cols = 80, Rows = 24, ReflowOnResize = false, Scrollback = 5000 });
    private IAgentTerminalSession? _session;
    private Action<byte[]>? _receive;
    private string? _selection;
    internal int Columns => Math.Max(20, _model.Terminal.Cols);
    internal int Rows => Math.Max(5, _model.Terminal.Rows);

    public AgentTerminalControl()
    {
        var app = Application.Current!;
        if (!app.Styles.OfType<TerminalTheme>().Any()) app.Styles.Add(new TerminalTheme());
        Model = _model;
        FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI, monospace");
        TerminalTextInputMethodClient.Attach(this);
        _model.UserInput += (_, e) =>
        {
            try { _session?.Write(e.Data.ToArray()); }
            catch (IOException) { Disconnect(); }
        };
        _model.SizeChanged += (_, _) => _session?.Resize(Columns, Rows);
        ContextRequested += async (_, e) => await ClipboardActionAsync(e.HasSelection ? e.SelectedText : null);
        AddHandler(KeyDownEvent, PreviewKey, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => ApplyPalette();
        AttachedToVisualTree += (_, _) => ApplyPalette();
    }

    private void ApplyPalette()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        string[] colors = dark
            ? ["#151B22","#D66F7B","#8DCB6E","#DDB858","#63A4DC","#C27CC8","#58BFD0","#D6DEE8",
               "#86919F","#EA8791","#A4DA82","#E8C96E","#82BDF0","#D794D8","#76D5E2","#F0F4F8"]
            : ["#FAFBFD","#B92236","#196C36","#865300","#174FB2","#94258D","#006B78","#384255",
               "#606C80","#C12A37","#147B40","#92620B","#215FC8","#922DA3","#027484","#182231"];
        var resources = Application.Current!.Resources;
        for (var i = 0; i < colors.Length; i++)
            resources[$"SvcSystems.UI.TerminalColor{i}"] = SolidColorBrush.Parse(colors[i]);
        resources["SvcSystems.UI.TerminalCaretBrush"] = SolidColorBrush.Parse(colors[15]);
        resources["SvcSystems.UI.TerminalSelectionBrush"] = SolidColorBrush.Parse("#667198CC");
        // Font changes invalidate cached text runs using the previous palette.
        var size = FontSize;
        FontSize = size + 0.01;
        FontSize = size;
        _model.UpdateDisplay();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (_model.Terminal.IsAlternateBufferActive || e.Delta.Y == 0) base.OnPointerWheelChanged(e);
        else { _model.HandlePointerWheel(e.Delta); e.Handled = true; }
    }

    private async void PreviewKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
        {
            if (HasSelection) _selection = SelectedText;
            return;
        }
        var selection = HasSelection ? SelectedText : _selection;
        _selection = null;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        if (e.Key == Key.V || (e.Key == Key.C && !string.IsNullOrEmpty(selection)))
        {
            e.Handled = true;
            await ClipboardActionAsync(e.Key == Key.C ? selection : null);
        }
    }

    private async Task ClipboardActionAsync(string? selected)
    {
        try
        {
            if (string.IsNullOrEmpty(selected)) await PasteFromClipboardAsync();
            else if (Avalonia.Controls.TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(selected);
                _model.ClearSelection();
            }
        }
        catch (System.Runtime.InteropServices.COMException) { /* Clipboard in use. */ }
    }

    internal void Connect(IAgentTerminalSession session)
    {
        Disconnect();
        _model.Feed("\u001bc\u001b[?1049l\u001b[2J\u001b[H\u001b[0m");
        _session = session;
        var decoder = Encoding.UTF8.GetDecoder();
        var pending = new StringBuilder();
        _receive = bytes =>
        {
            lock (pending)
            {
                var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
                var count = decoder.GetChars(bytes, 0, bytes.Length, chars, 0);
                if (count == 0) return;
                var schedule = pending.Length == 0;
                pending.Append(chars, 0, count);
                if (!schedule) return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (session != _session) return;
                string text;
                lock (pending) { text = pending.ToString(); pending.Clear(); }
                _model.Feed(text);
            });
        };
        session.DataReceived += _receive;
        session.Resize(Columns, Rows);
    }

    internal void Disconnect()
    {
        if (_session != null) _session.DataReceived -= _receive;
        _session = null;
        _receive = null;
    }

    internal void Send(string text) => _model.Send(text);
    internal bool Contains(string text)
    {
        var buffer = _model.Terminal.Buffer;
        return Enumerable.Range(0, buffer.Length).Any(i => buffer.GetLine(i)?.TranslateToString(true).Contains(text) == true);
    }
}
