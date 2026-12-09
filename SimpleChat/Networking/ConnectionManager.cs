using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SimpleChat.Models;
using SimpleChat.Persistence;

namespace SimpleChat.Networking;

public sealed class IncomingConnectionRequest
{
    public required PeerConnection Connection { get; init; }
    public required AuthHelloMessage Hello { get; init; }
    public required TaskCompletionSource<bool> Decision { get; init; }
}

public sealed class ConnectionManager : IAsyncDisposable
{
    private readonly KnownPeerStore _peers;
    private readonly LocalIdentity _identity;
    private readonly ConcurrentDictionary<string, PeerConnection> _connections = new();
    private readonly PortMapper _portMapper = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _listenCts;
    private int _localPort;

    public ConnectionManager(KnownPeerStore peers, LocalIdentity identity)
    {
        _peers = peers;
        _identity = identity;
    }

    public PortMapper PortMapper => _portMapper;
    public int LocalPort => _localPort;

    /// <summary>Public/NAT-mapped endpoint when available; otherwise null.</summary>
    public string? ExternalEndpoint => _portMapper.IsMapped ? _portMapper.ExternalEndpoint : null;

    /// <summary>LAN IP and listen port for local / same-network sharing.</summary>
    public string? LocalEndpoint =>
        _localPort > 0 ? $"{ResolveLocalIPv4()}:{_localPort}" : null;

    /// <summary>Preferred shareable endpoint (external if mapped, else local).</summary>
    public string? ShareEndpoint => ExternalEndpoint ?? LocalEndpoint;

    private static string ResolveLocalIPv4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
                continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(address.Address))
                    return address.Address.ToString();
            }
        }

        return "127.0.0.1";
    }

    public event EventHandler<IncomingConnectionRequest>? IncomingConnection;
    public event EventHandler<PeerConnection>? PeerConnected;
    public event EventHandler<PeerConnection>? PeerDisconnected;
    public event EventHandler<(PeerConnection Connection, ProtocolMessage Message)>? MessageReceived;

    public async Task StartAsync(CancellationToken ct = default)
    {
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        _localPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        await _portMapper.TryMapAsync(_localPort, ct).ConfigureAwait(false);

        _listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => AcceptLoopAsync(_listenCts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener is null)
            return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var connection = new PeerConnection(client, isInbound: true);
                WireConnection(connection);
                connection.Start();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep listening
            }
        }
    }

    public async Task<PeerConnection> ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        var client = new TcpClient();
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        var connection = new PeerConnection(client, isInbound: false);
        WireConnection(connection);

        var sessionKey = AesCipher.GenerateKey();
        // AuthHello is plaintext; enable encryption before the receive loop starts
        // so AuthAccept and later payloads decrypt correctly.
        await connection.SendImmediateAsync(new AuthHelloMessage
        {
            PeerId = _identity.PeerId,
            DisplayName = _identity.DisplayName,
            SessionKeyBase64 = Convert.ToBase64String(sessionKey)
        }, ct).ConfigureAwait(false);
        connection.EnableEncryption(sessionKey);
        connection.Start();

        return connection;
    }

    public PeerConnection? GetConnection(string peerId) =>
        _connections.TryGetValue(peerId, out var c) ? c : null;

    public IReadOnlyCollection<PeerConnection> ActiveConnections =>
        _connections.Values.ToList();

    private void WireConnection(PeerConnection connection)
    {
        connection.AuthHelloReceived += OnAuthHello;
        connection.MessageReceived += OnMessage;
        connection.Disconnected += OnDisconnected;
    }

    private async void OnAuthHello(object? sender, AuthHelloMessage hello)
    {
        if (sender is not PeerConnection connection)
            return;

        try
        {
            var sessionKey = Convert.FromBase64String(hello.SessionKeyBase64);
            connection.EnableEncryption(sessionKey);

            if (_peers.IsKnown(hello.PeerId))
            {
                await AcceptPeerAsync(connection, hello).ConfigureAwait(false);
                return;
            }

            var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            IncomingConnection?.Invoke(this, new IncomingConnectionRequest
            {
                Connection = connection,
                Hello = hello,
                Decision = decision
            });

            var accepted = await decision.Task.ConfigureAwait(false);
            if (accepted)
                await AcceptPeerAsync(connection, hello).ConfigureAwait(false);
            else
            {
                await connection.SendImmediateAsync(new AuthDenyMessage()).ConfigureAwait(false);
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task AcceptPeerAsync(PeerConnection connection, AuthHelloMessage hello)
    {
        _peers.Upsert(new KnownPeer
        {
            PeerId = hello.PeerId,
            DisplayName = hello.DisplayName,
            LastHost = connection.RemoteEndPoint?.Address.ToString(),
            LastPort = connection.RemoteEndPoint?.Port,
            CreatedUtc = DateTimeOffset.UtcNow
        });

        connection.MarkAuthenticated(hello.PeerId, hello.DisplayName);
        _connections[hello.PeerId] = connection;

        await connection.SendImmediateAsync(new AuthAcceptMessage
        {
            PeerId = _identity.PeerId,
            DisplayName = _identity.DisplayName
        }).ConfigureAwait(false);

        PeerConnected?.Invoke(this, connection);
    }

    private void OnMessage(object? sender, ProtocolMessage message)
    {
        if (sender is not PeerConnection connection)
            return;

        if (message is AuthAcceptMessage accept)
        {
            connection.MarkAuthenticated(accept.PeerId, accept.DisplayName);
            _peers.Upsert(new KnownPeer
            {
                PeerId = accept.PeerId,
                DisplayName = accept.DisplayName,
                LastHost = connection.RemoteEndPoint?.Address.ToString(),
                LastPort = connection.RemoteEndPoint?.Port,
                CreatedUtc = DateTimeOffset.UtcNow
            });
            _connections[accept.PeerId] = connection;
            PeerConnected?.Invoke(this, connection);
            return;
        }

        if (message is AuthDenyMessage)
        {
            _ = connection.DisposeAsync();
            return;
        }

        MessageReceived?.Invoke(this, (connection, message));
    }

    private void OnDisconnected(object? sender, EventArgs e)
    {
        if (sender is not PeerConnection connection)
            return;

        if (connection.RemotePeerId is not null)
            _connections.TryRemove(connection.RemotePeerId, out _);

        PeerDisconnected?.Invoke(this, connection);
    }

    public async ValueTask DisposeAsync()
    {
        _listenCts?.Cancel();
        try { _listener?.Stop(); } catch { /* ignore */ }

        foreach (var connection in _connections.Values)
            await connection.DisposeAsync().ConfigureAwait(false);

        _connections.Clear();
        await _portMapper.DisposeAsync().ConfigureAwait(false);
        _listenCts?.Dispose();
    }
}
