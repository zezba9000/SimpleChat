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
    private readonly object _gate = new();
    private readonly Dictionary<string, PeerConnection> _connections = new();
    private readonly HashSet<PeerConnection> _sockets = new();
    private readonly HashSet<string> _accepting = new();
    private readonly HashSet<string> _dialing = new();
    private readonly HashSet<string> _suppressAutoDial = new();
    private readonly SemaphoreSlim _retryWakeup = new(0, 1);
    private readonly PortMapper _portMapper = new();
    private readonly bool _enablePortMapping;
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenRegistration _startupCancellation;
    private TcpListener? _listener;
    private Task? _startTask;
    private Task? _disposeTask;
    private Task _acceptTask = Task.CompletedTask;
    private Task _reconnectTask = Task.CompletedTask;
    private int _localPort;

    public ConnectionManager(KnownPeerStore peers, LocalIdentity identity, bool enablePortMapping = true)
    {
        _peers = peers;
        _identity = identity;
        _enablePortMapping = enablePortMapping;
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

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
            return _startTask ??= StartCoreAsync(ct);
    }

    private async Task StartCoreAsync(CancellationToken ct)
    {
        _startupCancellation = ct.Register(_shutdown.Cancel);
        var lifetime = _shutdown.Token;
        lifetime.ThrowIfCancellationRequested();
        var preferred = _peers.Database.GetListenPort();
        try
        {
            _listener = Bind(preferred);
        }
        catch (SocketException) when (preferred != 0)
        {
            _listener = Bind(0);
        }
        try
        {
            _localPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _peers.Database.SaveListenPort(_localPort);
            if (_enablePortMapping)
                await _portMapper.TryMapAsync(_localPort, lifetime).ConfigureAwait(false);
            lifetime.ThrowIfCancellationRequested();
            _acceptTask = AcceptLoopAsync(_listener, lifetime);
            _reconnectTask = Task.Run(() => ReconnectKnownPeersAsync(lifetime));
        }
        catch
        {
            _listener.Stop();
            throw;
        }
    }

    private static TcpListener Bind(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        if (OperatingSystem.IsWindows())
            listener.ExclusiveAddressUse = true;
        try
        {
            listener.Start();
            return listener;
        }
        catch
        {
            listener.Stop();
            throw;
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                var connection = new PeerConnection(client, isInbound: true);
                StartConnection(connection, token => AcceptInboundAsync(connection, token));
                client = null; // Connection owns it now.
            }
            catch (Exception) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException)
            {
                // A reset while accepting one socket must not stop the listener.
            }
            finally { client?.Dispose(); }
        }
    }

    public Task<PeerConnection> ConnectAsync(string host, int port, CancellationToken ct = default) =>
        DialAsync(host, port, expectedId: null, ct);

    private async Task<PeerConnection> DialAsync(string host, int port, string? expectedId, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            if (expectedId is not null)
            {
                lock (_gate)
                {
                    if (_connections.TryGetValue(expectedId, out var existing))
                    {
                        client.Dispose();
                        return existing;
                    }
                    if (_accepting.Contains(expectedId))
                        throw new IOException("An inbound handshake is already in progress.");
                    // Only arbitrate a crossed dial once TCP actually connected. An
                    // unreachable old address must not block a working inbound path.
                    _dialing.Add(expectedId);
                }
            }
            var connection = new PeerConnection(client, isInbound: false);
            var key = AesCipher.GenerateKey();
            await connection.SendImmediateAsync(new AuthHelloMessage
            {
                PeerId = _identity.PeerId,
                DisplayName = _identity.DisplayName,
                SessionKeyBase64 = Convert.ToBase64String(key),
                ListenPort = _localPort > 0 ? _localPort : null,
                PublicPort = _portMapper.PublicPort,
                ExpectedPeerId = expectedId
            }, linked.Token).ConfigureAwait(false);
            connection.EnableEncryption(key);
            StartConnection(connection, async token =>
            {
                var reply = await connection.ReadHandshakeAsync(token).ConfigureAwait(false);
                if (expectedId is not null && (reply is AuthDenyMessage ||
                    reply is AuthAcceptMessage other && other.PeerId != expectedId))
                {
                    lock (_gate)
                        _suppressAutoDial.Add(expectedId);
                    return false;
                }
                return reply is AuthAcceptMessage accept &&
                    Activate(connection, accept.PeerId, accept.DisplayName, connection.RemoteEndPoint?.Port);
            });
            return connection;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private void StartConnection(PeerConnection connection, Func<CancellationToken, Task<bool>> handshake)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested)
            {
                connection.Close();
                _shutdown.Token.ThrowIfCancellationRequested();
            }
            _sockets.Add(connection);
            connection.MessageReceived += (_, message) => MessageReceived?.Invoke(this, (connection, message));
            connection.Disconnected += (_, _) => RemoveConnection(connection);
            connection.Start(handshake);
        }
    }

    private async Task<bool> AcceptInboundAsync(PeerConnection connection, CancellationToken ct)
    {
        if (await connection.ReadHandshakeAsync(ct).ConfigureAwait(false) is not AuthHelloMessage hello)
            return false;
        connection.EnableEncryption(Convert.FromBase64String(hello.SessionKeyBase64));
        if (hello.ExpectedPeerId is not null && hello.ExpectedPeerId != _identity.PeerId)
        {
            await connection.SendImmediateAsync(new AuthDenyMessage(), ct).ConfigureAwait(false);
            return false;
        }

        bool reserved;
        lock (_gate)
        {
            // Crossed startup dials: both ends keep the socket originated by the
            // lower peer ID. A peer starting alone can always dial in either direction.
            reserved = !string.IsNullOrWhiteSpace(hello.PeerId) && hello.PeerId != _identity.PeerId &&
                !_connections.ContainsKey(hello.PeerId) &&
                !(_dialing.Contains(hello.PeerId) && string.CompareOrdinal(_identity.PeerId, hello.PeerId) < 0) &&
                _accepting.Add(hello.PeerId);
        }
        if (!reserved)
            return false;
        try
        {
            if (!_peers.IsKnown(hello.PeerId))
            {
                var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var prompt = IncomingConnection;
                prompt?.Invoke(this, new IncomingConnectionRequest { Connection = connection, Hello = hello, Decision = decision });
                if (prompt is null || !await decision.Task.WaitAsync(ct).ConfigureAwait(false))
                {
                    await connection.SendImmediateAsync(new AuthDenyMessage(), ct).ConfigureAwait(false);
                    return false;
                }
            }
            await connection.SendImmediateAsync(new AuthAcceptMessage
            {
                PeerId = _identity.PeerId,
                DisplayName = _identity.DisplayName
            }, ct).ConfigureAwait(false);
            var port = hello.ReconnectPortFor(connection.RemoteEndPoint!.Address);
            return Activate(connection, hello.PeerId, hello.DisplayName, port);
        }
        finally
        {
            lock (_gate)
                _accepting.Remove(hello.PeerId);
        }
    }

    private bool Activate(PeerConnection connection, string peerId, string name, int? port)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(peerId) || peerId == _identity.PeerId ||
                _connections.ContainsKey(peerId) || (!connection.IsInbound && _accepting.Contains(peerId)))
                return false;
            _peers.Upsert(new KnownPeer
            {
                PeerId = peerId,
                DisplayName = name,
                LastHost = port.HasValue ? connection.RemoteEndPoint?.Address.ToString() : null,
                LastPort = port,
                CreatedUtc = DateTimeOffset.UtcNow
            });
            connection.MarkAuthenticated(peerId, name);
            _suppressAutoDial.Remove(peerId);
            _connections.Add(peerId, connection);
            PeerConnected?.Invoke(this, connection);
            return true;
        }
    }

    private void RemoveConnection(PeerConnection connection)
    {
        lock (_gate)
        {
            _sockets.Remove(connection);
            if (connection.RemotePeerId is { } id && _connections.GetValueOrDefault(id) == connection)
            {
                _connections.Remove(id);
                PeerDisconnected?.Invoke(this, connection);
                if (!_shutdown.IsCancellationRequested && _retryWakeup.CurrentCount == 0)
                    _retryWakeup.Release();
            }
        }
    }

    public PeerConnection? GetConnection(string peerId)
    {
        lock (_gate)
            return _connections.GetValueOrDefault(peerId);
    }

    public IReadOnlyCollection<PeerConnection> ActiveConnections
    {
        get { lock (_gate) return _connections.Values.ToArray(); }
    }

    private async Task ReconnectKnownPeersAsync(CancellationToken ct)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        int[] backoffSeconds = [1, 4, 15, 60];
        var backoff = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Parallel.ForEachAsync(_peers.GetAll(), options, async (peer, token) =>
            {
                if (peer.PeerId == _identity.PeerId || peer.LastPort is not (> 0 and <= 65535) ||
                    !IPAddress.TryParse(peer.LastHost, out var address) || !IsIndividualAddress(address))
                    return;
                lock (_gate)
                {
                    if (_suppressAutoDial.Contains(peer.PeerId) || _connections.ContainsKey(peer.PeerId) || _accepting.Contains(peer.PeerId))
                        return;
                }
                if (string.CompareOrdinal(_identity.PeerId, peer.PeerId) > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                PeerConnection? connection = null;
                try
                {
                    connection = await DialAsync(address.ToString(), peer.LastPort.Value, peer.PeerId, deadline.Token).ConfigureAwait(false);
                    // Bound the handshake too: a saved endpoint may now host something else.
                    await connection.Authentication.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                }
                finally
                {
                    if (connection is not null && !connection.Authentication.IsCompletedSuccessfully)
                        await connection.DisposeAsync().ConfigureAwait(false);
                    lock (_gate)
                        _dialing.Remove(peer.PeerId);
                }
            }).ConfigureAwait(false);

            if (await _retryWakeup.WaitAsync(TimeSpan.FromSeconds(backoffSeconds[backoff]), ct).ConfigureAwait(false))
            {
                // Give a restarting peer a chance to dial us, then try the opposite direction.
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                backoff = 0;
            }
            else
                backoff = Math.Min(backoff + 1, backoffSeconds.Length - 1);
        }
    }

    private static bool IsIndividualAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetwork
            ? !address.Equals(IPAddress.Any) && address.GetAddressBytes()[0] < 224
            : !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        _shutdown.Cancel();
        Task? startTask;
        lock (_gate)
            startTask = _startTask;
        if (startTask is not null)
            try { await startTask.ConfigureAwait(false); } catch { /* startup already failed */ }
        _listener?.Stop();
        PeerConnection[] sockets;
        lock (_gate)
            sockets = _sockets.ToArray();
        foreach (var connection in sockets)
            connection.Close();
        try { await Task.WhenAll(_acceptTask, _reconnectTask).ConfigureAwait(false); } catch (OperationCanceledException) { }
        foreach (var connection in sockets)
            await connection.DisposeAsync().ConfigureAwait(false);
        await _portMapper.DisposeAsync().ConfigureAwait(false);
        _retryWakeup.Dispose();
        _startupCancellation.Dispose();
        _shutdown.Dispose();
    }
}
