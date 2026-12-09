using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.Views;

namespace SimpleChat.ViewModels;

// Keep UI decisions testable without opening a microphone, capturing a desktop,
// or injecting OS input in a headless test.
internal interface ILiveMediaActions
{
    bool Available(string peer);
    LiveSessionState State(string peer, LiveKind kind);
    Task StartAsync(string peer, LiveKind kind);
    Task StopAsync(string peer, LiveKind kind, Guid session);
    Task RequestControlAsync(string peer, Guid session);
    Task ReleaseControlAsync(string peer, Guid session);
    bool TrySendInput(string peer, Guid session, RemoteInput input);
}

internal sealed class LiveMediaActions(LiveMediaService service) : ILiveMediaActions
{
    public bool Available(string peer) => service.Available(peer);
    public LiveSessionState State(string peer, LiveKind kind) => service.State(peer, kind);
    public Task StartAsync(string peer, LiveKind kind) => service.StartAsync(peer, kind);
    public Task StopAsync(string peer, LiveKind kind, Guid session) => service.StopAsync(peer, kind, session);
    public Task RequestControlAsync(string peer, Guid session) => service.RequestControlAsync(peer, session);
    public Task ReleaseControlAsync(string peer, Guid session) => service.ReleaseControlAsync(peer, session);
    public bool TrySendInput(string peer, Guid session, RemoteInput input) => service.TrySendInput(peer, session, input);
}

public sealed partial class LiveMediaPanelViewModel : ViewModelBase
{
    private readonly ILiveMediaActions _media;
    private readonly Func<Window?> _owner;
    private readonly Func<string, string> _name;
    private readonly Action<string> _notice;
    private readonly SemaphoreSlim _prompts = new(1, 1);
    private readonly Dictionary<string, ScreenViewerWindow> _viewers = [];
    private readonly object _frameLock = new();
    private Dictionary<string, (Guid Session, byte[] Jpeg)> _latest = [];
    private bool _framePosted;
    private string? _selected;
    private bool _closed;

    internal LiveMediaPanelViewModel(ILiveMediaActions media, Func<Window?> owner, Func<string, string> name,
        Action<string> notice)
    {
        _media = media;
        _owner = owner;
        _name = name;
        _notice = notice;
    }

    public ObservableCollection<LiveActivityViewModel> Activities { get; } = [];
    public bool IsAvailable => _selected is { } peer && !_closed && _media.Available(peer);

    internal void Select(string? peer)
    {
        _selected = peer;
        RefreshStartActions();
    }

    private bool CanStart(LiveKind kind) => IsAvailable && _media.State(_selected!, kind).Phase == LivePhase.Idle
        && !Activities.Any(a => a.Kind == kind);
    private bool CanShare() => CanStart(LiveKind.Screen);
    private bool CanCall() => CanStart(LiveKind.Voice);

    [RelayCommand(CanExecute = nameof(CanShare))]
    private Task ShareAsync() => CanShare() ? RunAsync(() => _media.StartAsync(_selected!, LiveKind.Screen)) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanCall))]
    private Task CallAsync() => CanCall() ? RunAsync(() => _media.StartAsync(_selected!, LiveKind.Voice)) : Task.CompletedTask;

    private void RefreshStartActions()
    {
        OnPropertyChanged(nameof(IsAvailable));
        ShareCommand.NotifyCanExecuteChanged();
        CallCommand.NotifyCanExecuteChanged();
    }

    internal void Changed(string peer) => Dispatcher.UIThread.Post(() => Refresh(peer));

    internal void Refresh(string peer)
    {
        if (_closed) return;
        foreach (var kind in new[] { LiveKind.Screen, LiveKind.Voice })
        {
            var state = _media.State(peer, kind);
            var old = Activities.FirstOrDefault(a => a.Peer == peer && a.Kind == kind);
            if (state.Phase == LivePhase.Idle)
            {
                if (old is not null) Activities.Remove(old);
            }
            else if (old?.State != state || old.Name != _name(peer))
            {
                var row = new LiveActivityViewModel(this, peer, _name(peer), kind, state);
                if (old is null) Activities.Add(row);
                else Activities[Activities.IndexOf(old)] = row;
            }

            if (kind != LiveKind.Screen) continue;
            var viewable = state is { Phase: LivePhase.Active, IsInitiator: false };
            if (_viewers.TryGetValue(peer, out var viewer) && (!viewable || viewer.Session != state.SessionId))
            {
                _viewers.Remove(peer);
                if (viewer.IsVisible) viewer.Close();
            }
            if (!viewable) continue;
            if (!_viewers.TryGetValue(peer, out viewer)) OpenViewer(peer, state);
            else if (viewer.IsVisible) viewer.UpdateControl(state.Control);
        }
        RefreshStartActions();
    }

    internal void View(string peer, Guid session)
    {
        var state = _media.State(peer, LiveKind.Screen);
        if (_closed || state.SessionId != session || state is not { Phase: LivePhase.Active, IsInitiator: false }) return;
        if (_viewers.TryGetValue(peer, out var viewer) && viewer.Session != session)
        {
            Refresh(peer);
            return;
        }
        if (viewer?.IsVisible == true)
        {
            if (viewer.WindowState == WindowState.Minimized) viewer.WindowState = WindowState.Normal;
            viewer.Activate();
        }
        else OpenViewer(peer, state);
    }

    private void OpenViewer(string peer, LiveSessionState state)
    {
        if (_owner() is not { IsVisible: true } owner) return;
        var viewer = new ScreenViewerWindow(_media, peer, _name(peer), state.SessionId, Report);
        _viewers[peer] = viewer;
        viewer.Closed += (_, _) =>
        {
            // Removing/replacing a viewer in Refresh is not a user hangup.
            if (_viewers.GetValueOrDefault(peer) == viewer)
                _ = StopAsync(peer, LiveKind.Screen, viewer.Session);
        };
        viewer.UpdateControl(state.Control);
        viewer.Show(owner);
    }

    internal Task StopAsync(string peer, LiveKind kind, Guid session) =>
        !_closed ? RunAsync(() => _media.StopAsync(peer, kind, session)) : Task.CompletedTask;

    internal Task RevokeAsync(string peer, Guid session) =>
        !_closed && _media.State(peer, LiveKind.Screen) is { Phase: LivePhase.Active, IsInitiator: true,
            Control: ControlPhase.Granted } state && state.SessionId == session
            ? RunAsync(() => _media.ReleaseControlAsync(peer, session)) : Task.CompletedTask;

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Report(ex.Message); }
    }

    private void Report(string message)
    {
        if (!_closed) _notice(message);
    }

    internal void Notice(string peer, string message) =>
        Dispatcher.UIThread.Post(() => Report($"{_name(peer)}: {message}"));

    internal Task<bool> ConfirmAsync(LiveInvite invite, CancellationToken ct, CancellationToken lifetime) =>
        Dispatcher.UIThread.InvokeAsync<bool>(async () =>
        {
            if (_closed || ct.IsCancellationRequested || lifetime.IsCancellationRequested) return false;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
            try
            {
                await _prompts.WaitAsync(linked.Token);
                try
                {
                    if (linked.IsCancellationRequested || _owner() is not { IsVisible: true } owner) return false;
                    var accepted = await new LiveInviteDialog().ShowInviteAsync(owner, invite, linked.Token);
                    return accepted && !linked.IsCancellationRequested;
                }
                finally { _prompts.Release(); }
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { return false; }
        });

    // At most one UI callback and one pending compressed image per peer, even if
    // the UI thread is busy. Do not retain frame history.
    internal void ScreenFrame(string peer, Guid session, byte[] jpeg)
    {
        lock (_frameLock)
        {
            if (_closed) return;
            if (_latest.TryGetValue(peer, out var previous) && previous.Session != session &&
                _media.State(peer, LiveKind.Screen).SessionId != session) return;
            _latest[peer] = (session, jpeg);
            if (_framePosted) return;
            _framePosted = true;
        }
        Dispatcher.UIThread.Post(PresentFrames, DispatcherPriority.Background);
    }

    private void PresentFrames()
    {
        Dictionary<string, (Guid Session, byte[] Jpeg)> pending;
        lock (_frameLock)
        {
            _framePosted = false;
            pending = _latest;
            _latest = [];
        }
        foreach (var (peer, frame) in pending)
        {
            if (_closed || _media.State(peer, LiveKind.Screen) is not { Phase: LivePhase.Active, IsInitiator: false } state ||
                state.SessionId != frame.Session) continue;
            if (!_viewers.TryGetValue(peer, out var open) || open.Session != frame.Session) Refresh(peer);
            if (_viewers.TryGetValue(peer, out var viewer) && viewer.Session == frame.Session && viewer.IsVisible)
                viewer.Present(frame.Jpeg);
        }
    }

    internal void Close()
    {
        lock (_frameLock)
        {
            _closed = true;
            _latest.Clear();
        }
        foreach (var viewer in _viewers.Values)
            if (viewer.IsVisible) viewer.Close();
        _viewers.Clear();
    }
}

public sealed partial class LiveActivityViewModel : ViewModelBase
{
    private readonly LiveMediaPanelViewModel _panel;
    internal LiveActivityViewModel(LiveMediaPanelViewModel panel, string peer, string name, LiveKind kind, LiveSessionState state)
        => (_panel, Peer, Name, Kind, State) = (panel, peer, name, kind, state);

    internal string Peer { get; }
    internal string Name { get; }
    internal LiveKind Kind { get; }
    internal LiveSessionState State { get; }
    public bool CanView => Kind == LiveKind.Screen && State is { Phase: LivePhase.Active, IsInitiator: false };
    public bool CanRevoke => Kind == LiveKind.Screen && State is { Phase: LivePhase.Active, IsInitiator: true, Control: ControlPhase.Granted };
    public string Status => (Kind, State.Phase, State.IsInitiator) switch
    {
        (LiveKind.Voice, LivePhase.Active, _) => $"Voice call with {Name}",
        (LiveKind.Voice, LivePhase.Outgoing, _) => $"Calling {Name}…",
        (LiveKind.Voice, _, _) => $"Incoming voice call from {Name}",
        (_, LivePhase.Active, true) => $"Sharing your screen with {Name}" + (CanRevoke ? " · Remote control allowed" : ""),
        (_, LivePhase.Active, false) => $"Viewing {Name}’s screen",
        (_, LivePhase.Outgoing, _) => $"Inviting {Name} to view your screen…",
        _ => $"Screen sharing invitation from {Name}"
    };
    public string StopLabel => State.Phase switch
    {
        LivePhase.Outgoing => "Cancel",
        LivePhase.Incoming => "Decline",
        _ => Kind == LiveKind.Voice ? "End call" : State.IsInitiator ? "Stop sharing" : "Stop viewing"
    };
    [RelayCommand] private Task StopAsync() => _panel.StopAsync(Peer, Kind, State.SessionId);
    [RelayCommand] private Task RevokeAsync() => _panel.RevokeAsync(Peer, State.SessionId);
    [RelayCommand] private void View() => _panel.View(Peer, State.SessionId);
}
