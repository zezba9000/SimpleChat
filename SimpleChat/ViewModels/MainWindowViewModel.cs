using System.Collections.ObjectModel;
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
    private Window? _window;

    public MainWindowViewModel(ChatAppService app)
    {
        _app = app;
        Settings = new SettingsViewModel(app);

        foreach (var peer in _app.Peers.GetAll())
            Peers.Add(peer);

        _app.IncomingConnection += OnIncomingConnection;
        _app.PeerConnected += OnPeerConnected;
        _app.PeerDisconnected += OnPeerDisconnected;
    }

    public SettingsViewModel Settings { get; }
    public ObservableCollection<KnownPeer> Peers { get; } = new();

    [ObservableProperty]
    private ViewModelBase? _currentPage;

    [ObservableProperty]
    private KnownPeer? _selectedPeer;

    [ObservableProperty]
    private string _statusText = "Starting…";

    [ObservableProperty]
    private bool _isSettingsVisible;

    public void AttachWindow(Window window) => _window = window;

    public async Task InitializeAsync()
    {
        try
        {
            await _app.StartAsync();
            Settings.Refresh();
            StatusText = _app.Connections.PortMapper.IsMapped
                ? $"Listening — {_app.Connections.ShareEndpoint}"
                : $"Listening locally on port {_app.Connections.LocalPort} (NAT unavailable)";
            ShowSettings();
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to start listener: {ex.Message}";
        }
    }

    partial void OnSelectedPeerChanged(KnownPeer? value)
    {
        if (value is null)
            return;

        if (CurrentPage is ChatSessionViewModel oldChat)
            oldChat.Detach();

        IsSettingsVisible = false;
        CurrentPage = new ChatSessionViewModel(_app, value, () => _window);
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
            await _app.Connections.ConnectAsync(host, port);
            StatusText = $"Connected to {host}:{port}, waiting for accept…";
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
            if (connection.RemotePeerId is null)
                return;

            var existing = Peers.FirstOrDefault(p => p.PeerId == connection.RemotePeerId);
            if (existing is null)
            {
                var peer = _app.Peers.GetById(connection.RemotePeerId);
                if (peer is not null)
                    Peers.Add(peer);
            }
            else if (connection.RemoteDisplayName is not null)
            {
                existing.DisplayName = connection.RemoteDisplayName;
            }

            if (CurrentPage is ChatSessionViewModel chat && chat.PeerId == connection.RemotePeerId)
                chat.SetConnected(true);

            StatusText = $"Connected to {connection.RemoteDisplayName ?? connection.RemotePeerId}";
        });
    }

    private void OnPeerDisconnected(object? sender, PeerConnection connection)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (CurrentPage is ChatSessionViewModel chat && chat.PeerId == connection.RemotePeerId)
                chat.SetConnected(false);

            StatusText = $"Disconnected from {connection.RemoteDisplayName ?? connection.RemotePeerId ?? "peer"}";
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
