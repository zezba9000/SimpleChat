using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;
using SimpleChat.Views;

namespace SimpleChat.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly ChatAppService _app;
    private readonly SemaphoreSlim _offerDialog = new(1, 1);
    // Declined offers have no completion callback; don't keep them alive.
    private readonly ConditionalWeakTable<DirectFileOffer, PeerListItemViewModel> _offerPeers = new();
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly NotificationSounds _sounds;
    private Window? _window;
    private PeerListItemViewModel? _directFileStatusPeer;

    public MainWindowViewModel(ChatAppService app) : this(app, NativeNotificationPlayer.PlayAsync) { }

    internal MainWindowViewModel(ChatAppService app, Func<NotificationCue, CancellationToken, Task> playSound,
        ILiveMediaActions? media = null)
    {
        _app = app;
        _sounds = new NotificationSounds(playSound, _windowLifetime.Token);
        Settings = new SettingsViewModel(app);
        Live = new LiveMediaPanelViewModel(media ?? new LiveMediaActions(app.LiveMedia), () => _window,
            id => Peers.FirstOrDefault(p => p.Peer.PeerId == id)?.DisplayName ?? id, message => StatusText = message);

        foreach (var peer in _app.Peers.GetAll())
            Peers.Add(new PeerListItemViewModel(peer));

        _app.IncomingConnection += OnIncomingConnection;
        _app.PeerConnected += OnPeerConnected;
        _app.PeerDisconnected += OnPeerDisconnected;
        _app.Connections.PortMappingChanged += OnPortMappingChanged;
        _app.Connections.VersionMismatch += OnVersionMismatch;

        if (Peers.Count > 0)
            SelectedPeer = Peers[0];
        else
            ShowSettings();
    }

    public SettingsViewModel Settings { get; }
    public LiveMediaPanelViewModel Live { get; }
    public ObservableCollection<PeerListItemViewModel> Peers { get; } = new();
    public bool NoPeers => Peers.Count == 0;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private PeerListItemViewModel? _selectedPeer;

    [ObservableProperty]
    private string _statusText = "Starting…";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDirectFileStatus))]
    private string? _directFileStatus;

    public bool HasDirectFileStatus => DirectFileStatus is not null;

    [ObservableProperty]
    private bool _isSettingsVisible;

    public void AttachWindow(Window window)
    {
        _window = window;
        var lifetime = _windowLifetime.Token;
        _app.LiveMedia.ConfirmAsync = (invite, ct) => Live.ConfirmAsync(invite, ct, lifetime);
        _app.LiveMedia.Changed += Live.Changed;
        _app.LiveMedia.ScreenFrame += Live.ScreenFrame;
        _app.LiveMedia.Notice += Live.Notice;
        window.Opened += (_, _) =>
        {
            foreach (var peer in Peers) Live.Refresh(peer.Peer.PeerId);
        };
        _app.ChooseDirectFileDestinationAsync = ChooseDirectFileDestinationAsync;
        _app.DirectFileReceiveFinished += OnDirectFileReceiveFinished;
        _app.MessageAdded += OnMessageAdded;
        window.Closed += (_, _) =>
        {
            _window = null;
            _app.LiveMedia.ConfirmAsync = null;
            _app.LiveMedia.Changed -= Live.Changed;
            _app.LiveMedia.ScreenFrame -= Live.ScreenFrame;
            _app.LiveMedia.Notice -= Live.Notice;
            Live.Close();
            _app.ChooseDirectFileDestinationAsync = null;
            _app.DirectFileReceiveFinished -= OnDirectFileReceiveFinished;
            _app.MessageAdded -= OnMessageAdded;
            _windowLifetime.Cancel();
            _windowLifetime.Dispose();
            _app.IncomingConnection -= OnIncomingConnection;
            _app.PeerConnected -= OnPeerConnected;
            _app.PeerDisconnected -= OnPeerDisconnected;
            _app.Connections.PortMappingChanged -= OnPortMappingChanged;
            _app.Connections.VersionMismatch -= OnVersionMismatch;
            if (CurrentPage is ChatSessionViewModel chat)
                chat.Detach();
        };
    }

    public async Task InitializeAsync()
    {
        try
        {
            await _app.StartAsync();
            Settings.Refresh();
            if (StatusText == "Starting…")
                StatusText = _app.Connections.PortMapper.IsMapped
                    ? $"Listening at {_app.Connections.ShareEndpoint}"
                    : $"Listening on local port {_app.Connections.LocalPort}";
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to start listener: {ex.Message}";
        }
    }

    private void OnPortMappingChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_window is null)
            return;
        Settings.Refresh();
        if (StatusText.StartsWith("Listening ", StringComparison.Ordinal) && _app.Connections.ExternalEndpoint is { } address)
            StatusText = $"Listening at {address}";
    });

    partial void OnSelectedPeerChanged(PeerListItemViewModel? value)
    {
        Live.Select(value?.Peer.PeerId);
        if (value is null)
            return;

        if (CurrentPage is ChatSessionViewModel oldChat)
            oldChat.Detach();

        IsSettingsVisible = false;
        CurrentPage = new ChatSessionViewModel(_app, value.Peer, () => _window,
            reportDirectFileStatus: status =>
            {
                // Transfers may finish on another page, but not report for a
                // removed chat (even if a new chat later reuses the same ID).
                if (_window is null || !Peers.Contains(value)) return;
                _directFileStatusPeer = value;
                DirectFileStatus = status;
            });
    }

    [RelayCommand]
    private void ShowSettings()
    {
        if (CurrentPage is ChatSessionViewModel oldChat)
            oldChat.Detach();

        SelectedPeer = null;
        IsSettingsVisible = true;
        Settings.Refresh();
        CurrentPage = Settings;
    }

    [RelayCommand]
    private async Task DeleteChatAsync()
    {
        if (_window is not { } owner || CurrentPage is not ChatSessionViewModel chat ||
            Peers.FirstOrDefault(p => p.Peer == chat.Peer) is not { } item)
            return;

        var dialog = new DeleteChatDialog { DataContext = chat };
        if (!await dialog.ShowDialog<bool>(owner) || _window != owner)
            return;

        StatusText = $"Deleting chat with {item.DisplayName}…";
        try
        {
            await _app.DeleteChatAsync(chat.PeerId);
        }
        catch (Exception ex)
        {
            if (_window == owner)
            {
                StatusText = $"Couldn't delete chat with {item.DisplayName}: {ex.Message}";
                if (CurrentPage is ChatSessionViewModel current && current.PeerId == chat.PeerId)
                    current.ActionError = StatusText;
            }
            return;
        }

        if (_window != owner) return;
        // Navigation detaches the old session. Don't steal selection if the
        // user already switched chats while the deletion was in progress.
        if (CurrentPage is ChatSessionViewModel active && active.Peer == item.Peer)
        {
            if (Peers.FirstOrDefault(p => p != item) is { } next)
                SelectedPeer = next;
            else
                ShowSettings();
        }
        Peers.Remove(item);
        OnPropertyChanged(nameof(NoPeers));
        if (_directFileStatusPeer == item)
        {
            _directFileStatusPeer = null;
            DirectFileStatus = null;
        }
        StatusText = $"Deleted chat with {item.DisplayName} on this device.";
    }

    [RelayCommand]
    private async Task NewConnectionAsync()
    {
        if (_window is null)
            return;

        var dialog = new NewConnectionDialog();
        var endpoint = await dialog.ShowDialog<string?>(_window);
        if (string.IsNullOrWhiteSpace(endpoint))
            return;

        if (!TryParseEndpoint(endpoint, out var host, out var port))
        {
            StatusText = "Invalid endpoint. Use IP:Port.";
            return;
        }

        try
        {
            StatusText = $"Connecting to {host}:{port}…";
            var connection = await _app.Connections.ConnectAsync(host, port);
            if (!connection.IsAuthenticated)
            {
                StatusText = $"Waiting for {host}:{port} to accept…";
                if (!await connection.Authentication)
                    StatusText = connection.AuthenticationFailure ?? $"Connection to {host}:{port} was declined or closed.";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Connection failed: {ex.Message}";
        }
    }

    private void OnVersionMismatch(object? sender, string reason) => Dispatcher.UIThread.Post(() =>
    {
        if (_window is not null) StatusText = reason;
    });

    private void OnIncomingConnection(object? sender, IncomingConnectionRequest request)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_window is null)
            {
                request.Decision.TrySetResult(false);
                return;
            }

            var dialog = new IncomingConnectionDialog
            {
                DataContext = new IncomingConnectionViewModel(request.Hello.DisplayName, request.Hello.PeerId)
            };
            var accepted = await dialog.ShowDialog<bool>(_window);
            request.Decision.TrySetResult(accepted);
        });
    }

    private void OnMessageAdded(object? sender, ChatMessage message)
    {
        // The service only publishes inbound additions after a successful new insert.
        if (message.Direction == MessageDirection.Inbound)
            _ = _sounds.NotifyAsync(NotificationCue.Message);
    }

    private Task<DirectFileDestination?> ChooseDirectFileDestinationAsync(DirectFileOffer offer, CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync<DirectFileDestination?>(async () =>
        {
            if (_window is not { } owner || ct.IsCancellationRequested ||
                Peers.FirstOrDefault(p => p.Peer.PeerId == offer.PeerId) is not { } item)
                return null;

            _offerPeers.Add(offer, item);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _windowLifetime.Token);
            try
            {
                await _offerDialog.WaitAsync(lifetime.Token);
                try
                {
                    if (lifetime.IsCancellationRequested)
                        return null;
                    _ = _sounds.NotifyAsync(NotificationCue.FileRequest);
                    var file = await new DirectFileOfferDialog().ShowOfferAsync(owner, offer, lifetime.Token);
                    if (file is null) return null;
                    if (lifetime.IsCancellationRequested)
                    {
                        file.Dispose();
                        return null;
                    }
                    // A picker can return a network volume. Opening its staging
                    // file must not block the UI thread.
                    var destination = await Task.Run(() => DirectFileDestinationFactory.ForStorageFile(file));
                    if (lifetime.IsCancellationRequested)
                    {
                        await destination.DisposeAsync();
                        return null;
                    }
                    StatusText = $"Receiving {offer.FileName} from {offer.DisplayName}…";
                    return destination;
                }
                finally { _offerDialog.Release(); }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return null; }
        });

    private void OnDirectFileReceiveFinished(object? sender, (DirectFileOffer Offer, bool Saved) result) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (_window is null || !_offerPeers.TryGetValue(result.Offer, out var item) || !Peers.Contains(item)) return;
            StatusText = result.Saved
                ? $"Saved {result.Offer.FileName} from {result.Offer.DisplayName}."
                : $"File transfer stopped: {result.Offer.FileName} was not saved.";
        });

    private void OnPeerConnected(object? sender, PeerConnection connection)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_window is null || connection.RemotePeerId is null)
                return;

            var item = Peers.FirstOrDefault(p => p.Peer.PeerId == connection.RemotePeerId);
            if (item is null)
            {
                var peer = _app.Peers.GetById(connection.RemotePeerId);
                if (peer is null)
                    return;
                item = new PeerListItemViewModel(peer);
                Peers.Add(item);
                OnPropertyChanged(nameof(NoPeers));
                if (Peers.Count == 1)
                    SelectedPeer = item;
            }
            if (connection.RemoteDisplayName is { } name)
                item.Peer.DisplayName = item.DisplayName = name;

            item.IsOnline = _app.Connections.GetConnection(connection.RemotePeerId)?.IsConnected == true;
            Live.Refresh(connection.RemotePeerId);
            if (CurrentPage is ChatSessionViewModel chat && chat.PeerId == connection.RemotePeerId)
            {
                chat.DisplayName = item.DisplayName;
                chat.SetConnected(item.IsOnline);
            }

            if (item.IsOnline)
                StatusText = $"Connected to {item.DisplayName}";
        });
    }

    private void OnPeerDisconnected(object? sender, PeerConnection connection)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var id = connection.RemotePeerId;
            if (_window is null || id is null || _app.Connections.GetConnection(id)?.IsConnected == true)
                return;
            var item = Peers.FirstOrDefault(p => p.Peer.PeerId == id);
            if (item is null) return;
            item.IsOnline = false;
            Live.Refresh(id);
            if (CurrentPage is ChatSessionViewModel chat && chat.PeerId == id)
                chat.SetConnected(false);

            StatusText = $"{connection.RemoteDisplayName ?? id} is offline";
        });
    }

    private static bool TryParseEndpoint(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var trimmed = endpoint.Trim();
        var idx = trimmed.LastIndexOf(':');
        if (idx <= 0 || idx == trimmed.Length - 1)
            return false;
        host = trimmed[..idx].Trim();
        return int.TryParse(trimmed[(idx + 1)..], out port) && port is > 0 and <= 65535;
    }
}
