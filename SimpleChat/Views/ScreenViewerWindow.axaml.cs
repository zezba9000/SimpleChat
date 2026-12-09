using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using SimpleChat.Models;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class ScreenViewerWindow : Window
{
    private readonly ILiveMediaActions? _media;
    private readonly string _peer = "";
    private readonly Action<string>? _report;
    private readonly HashSet<RemoteInputKind> _buttonsDown = [];
    private readonly HashSet<PhysicalKey> _keysDown = [];
    private IPointer? _captured;
    private Bitmap? _bitmap;
    private ControlPhase _control;
    private bool _sentInput;
    private bool _releasing;
    internal Guid Session { get; }

    public ScreenViewerWindow()
    {
        InitializeComponent();
        Surface.PointerMoved += OnMove;
        Surface.PointerPressed += OnPress;
        Surface.PointerReleased += OnRelease;
        Surface.PointerWheelChanged += OnWheel;
        Surface.PointerCaptureLost += (_, _) => { if (_captured is not null) ResetInput(); };
        Surface.LostFocus += (_, _) => ResetInput();
        Deactivated += (_, _) => ResetInput();
        AddHandler(KeyDownEvent, OnViewerKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnViewerKeyUp, RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            ResetInput();
            ScreenImage.Source = null;
            _bitmap?.Dispose();
            _bitmap = null;
        };
    }

    internal ScreenViewerWindow(ILiveMediaActions media, string peer, string name, Guid session, Action<string> report) : this()
    {
        (_media, _peer, Session, _report) = (media, peer, session, report);
        Title = $"{name}’s screen — SimpleChat";
    }

    internal void Present(byte[] jpeg)
    {
        Bitmap next;
        try
        {
            using var stream = new MemoryStream(jpeg, writable: false);
            next = new Bitmap(stream);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A truncated frame must not crash the UI thread or erase the last good frame.
            return;
        }
        var old = _bitmap;
        _bitmap = next;
        ScreenImage.Source = next;
        Placeholder.IsVisible = false;
        old?.Dispose();
    }

    internal void UpdateControl(ControlPhase control)
    {
        if (_control == ControlPhase.Granted && control != _control) ResetInput();
        _control = control;
        (ControlStatus.Text, ControlAction.Content) = control switch
        {
            ControlPhase.Granted => ("Control allowed · Click image to control · Esc releases", "Release control"),
            ControlPhase.Requested => ("Waiting for control permission…", "Cancel request"),
            _ => ("View only", "Request control")
        };
    }

    private bool IsCurrent(ControlPhase control) =>
        _media?.State(_peer, LiveKind.Screen) is { Phase: LivePhase.Active, IsInitiator: false } state &&
        state.SessionId == Session && state.Control == control;

    private async void OnControlAction(object? sender, RoutedEventArgs e)
    {
        if (!IsCurrent(_control)) return;
        if (_control != ControlPhase.Off) { await ReleaseAsync(); return; }
        try { await _media!.RequestControlAsync(_peer, Session); }
        catch (Exception ex) { _report?.Invoke(ex.Message); }
    }

    private async Task ReleaseAsync()
    {
        if (_releasing || !(IsCurrent(ControlPhase.Granted) || IsCurrent(ControlPhase.Requested))) return;
        _releasing = true;
        try
        {
            ResetInput();
            await _media!.ReleaseControlAsync(_peer, Session);
        }
        catch (Exception ex) { _report?.Invoke(ex.Message); }
        finally { _releasing = false; }
    }

    private bool Granted => !_releasing && _control == ControlPhase.Granted && IsCurrent(ControlPhase.Granted);
    private bool CanSend => IsActive && Surface.IsFocused && _bitmap is not null && Granted;

    // Match Image.Stretch=Uniform including the centered letterbox/pillarbox.
    internal static Point? Normalize(Size viewport, Size image, Point p)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || image.Width <= 0 || image.Height <= 0) return null;
        var scale = Math.Min(viewport.Width / image.Width, viewport.Height / image.Height);
        var w = image.Width * scale;
        var h = image.Height * scale;
        var x = (p.X - (viewport.Width - w) / 2) / w;
        var y = (p.Y - (viewport.Height - h) / 2) / h;
        return x is >= 0 and <= 1 && y is >= 0 and <= 1 ? new Point(x, y) : null;
    }

    private Point? Map(PointerEventArgs e) => _bitmap is null ? null :
        Normalize(Surface.Bounds.Size, _bitmap.Size, e.GetPosition(Surface));

    private bool Send(RemoteInput input)
    {
        if (!CanSend || !_media!.TrySendInput(_peer, Session, input)) return false;
        _sentInput = true;
        return true;
    }

    private void OnMove(object? sender, PointerEventArgs e)
    {
        if (CanSend && Map(e) is { } p) e.Handled = Send(new(RemoteInputKind.Move, p.X, p.Y));
    }

    private void OnPress(object? sender, PointerPressedEventArgs e)
    {
        if (!Granted || !IsActive || Map(e) is not { } p) return;
        var kind = e.GetCurrentPoint(Surface).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed => RemoteInputKind.LeftDown,
            PointerUpdateKind.RightButtonPressed => RemoteInputKind.RightDown,
            PointerUpdateKind.MiddleButtonPressed => RemoteInputKind.MiddleDown,
            _ => (RemoteInputKind?)null
        };
        if (kind is null || !Surface.Focus() || !Send(new(kind.Value, p.X, p.Y))) return;
        _buttonsDown.Add(kind.Value);
        _captured = e.Pointer;
        e.Pointer.Capture(Surface);
        e.Handled = true;
    }

    private void OnRelease(object? sender, PointerReleasedEventArgs e)
    {
        var (down, up) = e.GetCurrentPoint(Surface).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonReleased => (RemoteInputKind.LeftDown, RemoteInputKind.LeftUp),
            PointerUpdateKind.RightButtonReleased => (RemoteInputKind.RightDown, RemoteInputKind.RightUp),
            PointerUpdateKind.MiddleButtonReleased => (RemoteInputKind.MiddleDown, RemoteInputKind.MiddleUp),
            _ => (RemoteInputKind.Reset, RemoteInputKind.Reset)
        };
        if (!_buttonsDown.Remove(down)) return;
        e.Handled = true;
        if (Map(e) is not { } p || !Send(new(up, p.X, p.Y)))
            ResetInput(); // A drag ended outside the image. Never leave a remote button depressed.
        else if (_buttonsDown.Count == 0) DropCapture();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        var delta = (int)Math.Round(Math.Clamp(e.Delta.Y * 120, -1200, 1200));
        if (delta != 0 && CanSend && Map(e) is { } p)
            e.Handled = Send(new(RemoteInputKind.Wheel, p.X, p.Y, delta));
    }

    private async void OnViewerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (IsCurrent(ControlPhase.Granted) || IsCurrent(ControlPhase.Requested))
            {
                e.Handled = true;
                await ReleaseAsync();
            }
            return;
        }
        if (e.PhysicalKey != PhysicalKey.None && Send(new(RemoteInputKind.KeyDown, Value: (int)e.PhysicalKey)))
        {
            _keysDown.Add(e.PhysicalKey);
            e.Handled = true;
        }
    }

    private void OnViewerKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_keysDown.Remove(e.PhysicalKey)) return;
        e.Handled = true;
        if (!Send(new(RemoteInputKind.KeyUp, Value: (int)e.PhysicalKey))) ResetInput();
    }

    private void DropCapture()
    {
        var pointer = _captured;
        _captured = null;
        if (pointer?.Captured == Surface) pointer.Capture(null);
    }

    private void ResetInput()
    {
        if (_sentInput && IsCurrent(ControlPhase.Granted))
            _media!.TrySendInput(_peer, Session, new(RemoteInputKind.Reset));
        _sentInput = false;
        _buttonsDown.Clear();
        _keysDown.Clear();
        DropCapture();
    }
}
