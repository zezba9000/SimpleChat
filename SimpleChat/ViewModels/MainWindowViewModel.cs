using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Networking;
using SimpleChat.Services;
using SimpleChat.Views;

namespace SimpleChat.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly ChatAppService _app;
    private Window? _window;

    public MainWindowViewModel(ChatAppService app)
    {
        _app = app;
        Settings = new SettingsViewModel(app);

        foreach (var peer in _app.Peers.GetAll())
            Peers.Add(new PeerListItemViewModel(peer));

        _app.IncomingConnection += OnIncomingConnection;
        _app.PeerConnected += OnPeerConnected;
        _app.PeerDisconnected += OnPeerDisconnected;
        _app.Connections.PortMappingChanged += OnPortMappingChanged;

        if (Peers.Count > 0)
            SelectedPeer = Peers[0];
        else
            ShowSettings();
    }

    public SettingsViewModel Settings { get; }
    public ObservableCollection<PeerListItemViewModel> Peers { get; } = new();
    public bool NoPeers => Peers.Count == 0;

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private PeerListItemViewModel? _selectedPeer;

    [ObservableProperty]
    private string _statusText = "Starting…";

    [ObservableProperty]
    private bool _isSettingsVisible;

    public void AttachWindow(Window window)
    {
        _window = window;
        window.Closed += (_, _) =>
        {
            _window = null;
            _app.IncomingConnection -= OnIncomingConnection;
            _app.PeerConnected -= OnPeerConnected;
            _app.PeerDisconnected -= OnPeerDisconnected;
            _app.Connections.PortMappingChanged -= OnPortMappingChanged;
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
        if (value is null)
            return;

        if (CurrentPage is ChatSessionViewModel oldChat)
            oldChat.Detach();

        IsSettingsVisible = false;
        CurrentPage = new ChatSessionViewModel(_app, value.Peer, () => _window);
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
                    StatusText = $"Connection to {host}:{port} was declined or closed.";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Connection failed: {ex.Message}";
        }
    }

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
            if (id is null || _app.Connections.GetConnection(id)?.IsConnected == true)
                return;
            var item = Peers.FirstOrDefault(p => p.Peer.PeerId == id);
            if (item is not null)
                item.IsOnline = false;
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
