using System.Net;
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
    // Track the expected/announced ID before authentication so deleting a chat
    // can also cancel a pending reconnect or an unanswered inbound invitation.
    private readonly Dictionary<PeerConnection, string?> _sockets = new();
    private readonly HashSet<string> _accepting = new();
    private readonly Dictionary<string, long> _forgottenAt = new();
    private readonly SemaphoreSlim _forgetGate = new(1, 1);
    private string? _forgetting;
    private long _generation;
    private readonly ReconnectRoutes _routes = new();
    private readonly SemaphoreSlim _retryWakeup = new(0, 1);
    private readonly PortMapper _portMapper;
    private readonly LanDiscovery? _discovery;
    private readonly bool _enablePortMapping;
    private readonly int _liveMediaVersion;
    private readonly CancellationTokenSource _shutdown = new();
    private CancellationTokenRegistration _startupCancellation;
    private TcpListener? _listener;
    private Task? _startTask;
    private Task? _disposeTask;
    private Task _acceptTask = Task.CompletedTask;
    private Task _reconnectTask = Task.CompletedTask;
    private Task _discoveryTask = Task.CompletedTask;
    private Task _mappingTask = Task.CompletedTask;
    private volatile int _localPort;
    private volatile IPAddress? _connectedLanAddress;

    public ConnectionManager(KnownPeerStore peers, LocalIdentity identity, bool enablePortMapping = true,
        bool enableLanDiscovery = true)
        : this(peers, identity, enablePortMapping ? new PortMapper() : null, enableLanDiscovery ? new LanDiscovery() : null) { }

    internal ConnectionManager(KnownPeerStore peers, LocalIdentity identity, PortMapper? portMapper, LanDiscovery? discovery,
        bool? enableLiveMedia = null)
    {
        _peers = peers;
        _identity = identity;
        _enablePortMapping = portMapper is not null;
        _portMapper = portMapper ?? new PortMapper();
        _discovery = discovery;
        _liveMediaVersion = (enableLiveMedia ?? OperatingSystem.IsWindows()) ? 1 : 0;
    }

    public PortMapper PortMapper => _portMapper;
    public int LocalPort => _localPort;

    /// <summary>Public/NAT-mapped endpoint when available; otherwise null.</summary>
    public string? ExternalEndpoint => _portMapper.ExternalEndpoint;

    /// <summary>LAN IP and listen port for local / same-network sharing.</summary>
    public string? LocalEndpoint =>
        _localPort > 0 ? $"{LanInterface.SelectLocalAddress(LanInterface.Enumerate(), _connectedLanAddress, _portMapper.LocalAddress)}:{_localPort}" : null;

    /// <summary>Preferred shareable endpoint (external if mapped, else local).</summary>
    public string? ShareEndpoint => ExternalEndpoint ?? LocalEndpoint;

    public event EventHandler? PortMappingChanged;
    public event EventHandler<IncomingConnectionRequest>? IncomingConnection;
    internal event EventHandler<string>? VersionMismatch;
    public event EventHandler<PeerConnection>? PeerConnected;
    public event EventHandler<PeerConnection>? PeerDisconnected;
    public event EventHandler<(PeerConnection Connection, ProtocolMessage Message)>? MessageReceived;

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            return _startTask ??= Task.Run(() => StartCore(ct));
        }
    }

    private void StartCore(CancellationToken ct)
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
            lifetime.ThrowIfCancellationRequested();
            _portMapper.SetListening(_localPort, _enablePortMapping);
            _acceptTask = AcceptLoopAsync(_listener, lifetime);
            _reconnectTask = Task.Run(() => ReconnectKnownPeersAsync(lifetime));
            if (_discovery is not null)
            {
                lock (_gate)
                    foreach (var peer in _peers.GetAll())
                        _discovery.Remember(peer.PeerId);
                _discoveryTask = Task.Run(() => _discovery.RunAsync(_identity.PeerId, _localPort, OnLanRoute, lifetime));
            }
            if (_enablePortMapping)
                _mappingTask = Task.Run(async () =>
                {
                    await _portMapper.TryMapAsync(_localPort, lifetime).ConfigureAwait(false);
                    if (!lifetime.IsCancellationRequested)
                        PortMappingChanged?.Invoke(this, EventArgs.Empty);
                });
        }
        catch
        {
            _shutdown.Cancel();
            _listener.Stop();
            _localPort = 0;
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
                var generation = Generation;
                var connection = new PeerConnection(client, isInbound: true);
                lock (_gate)
                    StartConnection(connection, null, token => AcceptInboundAsync(connection, generation, token));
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

    private long Generation { get { lock (_gate) return _generation; } }

    // Checked under _gate. A manual dial has no peer ID until the reply;
    // compare against when it *started*, not when its identity became known.
    private bool IsCurrent(string peerId, long generation) =>
        peerId != _forgetting && generation >= _forgottenAt.GetValueOrDefault(peerId);

    public Task<PeerConnection> ConnectAsync(string host, int port, CancellationToken ct = default) =>
        DialAsync(host, port, expectedId: null, Generation, ct);

    private async Task<PeerConnection> DialAsync(string host, int port, string? expectedId, long generation, CancellationToken ct,
        IPAddress? localAddress = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var client = localAddress is null ? new TcpClient() : new TcpClient(new IPEndPoint(localAddress, 0));
        try
        {
            await client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            PeerConnection connection;
            Task helloSent;
            lock (_gate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (expectedId is not null)
                {
                    if (!IsCurrent(expectedId, generation))
                        throw new IOException("The chat was deleted during this reconnect attempt.");
                    if (_connections.TryGetValue(expectedId, out var existing))
                    {
                        client.Dispose();
                        return existing;
                    }
                    if (_accepting.Contains(expectedId))
                        throw new IOException("An inbound handshake is already in progress.");
                }
                connection = new PeerConnection(client, isInbound: false);
                helloSent = SendHelloAsync(connection, expectedId, linked.Token);
                StartConnection(connection, expectedId, async token =>
                {
                    await helloSent.ConfigureAwait(false);
                    return await AcceptReplyAsync(connection, expectedId, generation, token).ConfigureAwait(false);
                });
            }
            await helloSent.ConfigureAwait(false);
            return connection;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task SendHelloAsync(PeerConnection connection, string? expectedId, CancellationToken ct)
    {
        var key = AesCipher.GenerateKey();
        await connection.SendImmediateAsync(new AuthHelloMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = _identity.PeerId,
            DisplayName = _identity.DisplayName,
            SessionKeyBase64 = Convert.ToBase64String(key),
            SupportsReceipts = true,
            SupportsDeleteReceipts = true,
            SupportsHistorySync = true,
            SupportsDirectFiles = true,
            LiveMediaVersion = _liveMediaVersion,
            ListenPort = _localPort > 0 ? _localPort : null,
            PublicPort = _portMapper.PublicPort,
            ExpectedPeerId = expectedId
        }, ct).ConfigureAwait(false);
        connection.EnableEncryption(key);
    }

    private async Task<bool> AcceptReplyAsync(PeerConnection connection, string? expectedId, long generation,
        CancellationToken ct)
    {
        var reply = await connection.ReadHandshakeAsync(ct).ConfigureAwait(false);
        // A release mismatch can disappear after an update. Unlike an identity mismatch
        // or a user's denial, it must not blacklist the saved route for future retries.
        if (reply is AuthDenyMessage { VersionMismatch: true } denial)
        {
            ReportVersionMismatch(connection, denial.AppVersion);
            return false;
        }
        if (expectedId is not null && (reply is AuthDenyMessage ||
            reply is AuthAcceptMessage other && other.PeerId != expectedId))
        {
            var remote = connection.RemoteEndPoint!;
            var address = remote.Address.IsIPv4MappedToIPv6 ? remote.Address.MapToIPv4() : remote.Address;
            lock (_gate)
                if (IsCurrent(expectedId, generation))
                    _routes.Reject(expectedId, new IPEndPoint(address, remote.Port));
            return false;
        }
        if (reply is not AuthAcceptMessage accept)
            return false;
        if (accept.AppVersion != AppRelease.Version)
        {
            ReportVersionMismatch(connection, accept.AppVersion);
            return false;
        }
        connection.SupportsReceipts = accept.SupportsReceipts;
        connection.SupportsDeleteReceipts = accept.SupportsDeleteReceipts;
        connection.SupportsHistorySync = accept.SupportsHistorySync;
        connection.SupportsDirectFiles = accept.SupportsDirectFiles;
        connection.SupportsLiveMedia = _liveMediaVersion == 1 && accept.LiveMediaVersion == 1;
        return Activate(connection, accept.PeerId, accept.DisplayName, connection.RemoteEndPoint?.Port,
            LocalLinkAddress(connection), generation);
    }

    // Called with _gate held: registration and starting the task must be atomic
    // with respect to the socket snapshot taken by ForgetPeerAsync or shutdown.
    private void StartConnection(PeerConnection connection, string? expectedId, Func<CancellationToken, Task<bool>> handshake)
    {
        if (_shutdown.IsCancellationRequested)
        {
            connection.Close();
            _shutdown.Token.ThrowIfCancellationRequested();
        }
        _sockets.Add(connection, expectedId);
        connection.MessageReceived += (_, message) => MessageReceived?.Invoke(this, (connection, message));
        connection.Disconnected += (_, _) => RemoveConnection(connection);
        connection.Start(handshake);
    }

    private async Task<bool> AcceptInboundAsync(PeerConnection connection, long generation, CancellationToken ct)
    {
        if (await connection.ReadHandshakeAsync(ct).ConfigureAwait(false) is not AuthHelloMessage hello)
            return false;
        connection.EnableEncryption(Convert.FromBase64String(hello.SessionKeyBase64));
        if (hello.ExpectedPeerId is not null && hello.ExpectedPeerId != _identity.PeerId)
        {
            await connection.SendImmediateAsync(new AuthDenyMessage(), ct).ConfigureAwait(false);
            return false;
        }
        if (hello.AppVersion != AppRelease.Version)
        {
            ReportVersionMismatch(connection, hello.AppVersion);
            await connection.SendImmediateAsync(new AuthDenyMessage
            {
                VersionMismatch = true, AppVersion = AppRelease.Version
            }, ct).ConfigureAwait(false);
            return false;
        }

        bool reserved;
        lock (_gate)
        {
            // Crossed startup dials: both ends keep the socket originated by the
            // lower peer ID. A peer starting alone can always dial in either direction.
            reserved = !string.IsNullOrWhiteSpace(hello.PeerId) && hello.PeerId != _identity.PeerId &&
                IsCurrent(hello.PeerId, generation) &&
                !_connections.ContainsKey(hello.PeerId) &&
                !(string.CompareOrdinal(_identity.PeerId, hello.PeerId) < 0 &&
                  _sockets.Any(s => !s.Key.IsInbound && s.Value == hello.PeerId)) &&
                _accepting.Add(hello.PeerId);
            if (reserved)
                _sockets[connection] = hello.PeerId;
        }
        if (!reserved)
            return false;
        try
        {
            if (!_peers.IsKnown(hello.PeerId))
            {
                // Automatic retries from a removed peer can arrive after a
                // restart. A manual invitation (no expected ID) still prompts.
                if (hello.ExpectedPeerId is not null && _peers.WasForgotten(hello.PeerId))
                {
                    await connection.SendImmediateAsync(new AuthDenyMessage(), ct).ConfigureAwait(false);
                    return false;
                }
                var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var prompt = IncomingConnection;
                prompt?.Invoke(this, new IncomingConnectionRequest { Connection = connection, Hello = hello, Decision = decision });
                if (prompt is null || !await decision.Task.WaitAsync(ct).ConfigureAwait(false))
                {
                    await connection.SendImmediateAsync(new AuthDenyMessage(), ct).ConfigureAwait(false);
                    return false;
                }
            }
            // An on-link LAN may use publicly routable addresses. It still
            // reaches the listener directly rather than through the WAN mapping.
            var local = LocalLinkAddress(connection);
            var port = local is not null
                ? (hello.ListenPort is > 0 and <= 65535 ? hello.ListenPort : null)
                : hello.ReconnectPortFor(connection.RemoteEndPoint!.Address);
            // Once the caller observes Accept it can disconnect immediately.
            // Commit the user's decision before telling it to remember us.
            RememberPeer(connection, hello.PeerId, hello.DisplayName, port);
            await connection.SendImmediateAsync(new AuthAcceptMessage
            {
                AppVersion = AppRelease.Version,
                PeerId = _identity.PeerId,
                SupportsReceipts = true,
                SupportsDeleteReceipts = true,
                SupportsHistorySync = true,
                SupportsDirectFiles = true,
                LiveMediaVersion = _liveMediaVersion == 1 && hello.LiveMediaVersion == 1 ? 1 : 0,
                DisplayName = _identity.DisplayName
            }, ct).ConfigureAwait(false);
            connection.SupportsReceipts = hello.SupportsReceipts;
            connection.SupportsDeleteReceipts = hello.SupportsDeleteReceipts;
            connection.SupportsHistorySync = hello.SupportsHistorySync;
            connection.SupportsDirectFiles = hello.SupportsDirectFiles;
            connection.SupportsLiveMedia = _liveMediaVersion == 1 && hello.LiveMediaVersion == 1;
            return Activate(connection, hello.PeerId, hello.DisplayName, port, local, generation);
        }
        finally
        {
            lock (_gate)
                _accepting.Remove(hello.PeerId);
        }
    }

    private void ReportVersionMismatch(PeerConnection connection, string? remoteVersion)
    {
        // Only put a canonical version on screen, never arbitrary peer-supplied text.
        var remote = string.IsNullOrWhiteSpace(remoteVersion) ? "not reported" :
            Version.TryParse(remoteVersion, out var parsed) && parsed.ToString() == remoteVersion ? remoteVersion : "invalid";
        var endpoint = connection.IsInbound ? connection.RemoteEndPoint?.Address.ToString() : connection.RemoteEndPoint?.ToString();
        var reason = $"Connection to {endpoint} blocked: SimpleChat version mismatch (local: {AppRelease.Version}, peer: {remote}). Both peers must use the same release.";
        connection.AuthenticationFailure = reason;
        VersionMismatch?.Invoke(this, reason);
    }

    private static IPAddress? LocalLinkAddress(PeerConnection connection)
    {
        if (connection.LocalEndPoint?.Address is not { } address || connection.RemoteEndPoint is not { } remote)
            return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return LanInterface.Enumerate().Any(l => l.Address.Equals(address) && l.IsOnLink(remote.Address)) ? address : null;
    }

    private bool Activate(PeerConnection connection, string peerId, string name, int? port, IPAddress? local, long generation)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || string.IsNullOrWhiteSpace(peerId) || peerId == _identity.PeerId ||
                !IsCurrent(peerId, generation) ||
                _connections.ContainsKey(peerId) || (!connection.IsInbound && _accepting.Contains(peerId)))
                return false;
            if (!connection.IsInbound)
                RememberPeer(connection, peerId, name, port);
            connection.MarkAuthenticated(peerId, name);
            _routes.Connected(peerId);
            if (local is not null) _connectedLanAddress = local;
            _sockets[connection] = peerId;
            _connections.Add(peerId, connection);
            PeerConnected?.Invoke(this, connection);
            return true;
        }
    }

    private void RememberPeer(PeerConnection connection, string peerId, string name, int? port)
    {
        _peers.Upsert(new KnownPeer
        {
            PeerId = peerId, DisplayName = name,
            LastHost = port.HasValue ? connection.RemoteEndPoint?.Address.ToString() : null,
            LastPort = port, CreatedUtc = DateTimeOffset.UtcNow
        });
        _discovery?.Remember(peerId);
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

    internal async Task ForgetPeerAsync(string peerId, Action deleteLocalData)
    {
        Task turn;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
            turn = _forgetGate.WaitAsync();
        }
        await turn.ConfigureAwait(false);
        try
        {
            PeerConnection[] sockets;
            lock (_gate)
            {
                _forgetting = peerId;
                sockets = _sockets.Where(s => s.Value == peerId).Select(s => s.Key).ToArray();
            }
            // Closing a socket runs cancellation callbacks; draining it waits for
            // its receive and disconnect handlers. Neither may hold the manager lock.
            foreach (var socket in sockets)
                socket.Close();
            foreach (var socket in sockets)
                await socket.DisposeAsync().ConfigureAwait(false);
            // Offline deletion may reach here synchronously from the UI; the
            // transaction and attachment cleanup must not run on the dispatcher.
            await Task.Run(deleteLocalData).ConfigureAwait(false);
            lock (_gate)
            {
                _routes.Forget(peerId);
                _discovery?.Forget(peerId);
            }
        }
        finally
        {
            lock (_gate)
            {
                _forgottenAt[peerId] = ++_generation;
                _forgetting = null;
            }
            _forgetGate.Release();
        }
    }

    private void OnLanRoute(string id, PeerRoute route)
    {
        lock (_gate)
        {
            // A beacon may have been decoded before Forget removed its identity.
            if (id == _identity.PeerId || _shutdown.IsCancellationRequested || id == _forgetting ||
                _discovery?.Recognizes(id) != true) return;
            if (_routes.Observe(id, route) && !_connections.ContainsKey(id) && _retryWakeup.CurrentCount == 0)
                _retryWakeup.Release();
        }
    }

    private PeerRoute[] RoutesFor(KnownPeer peer, long generation)
    {
        lock (_gate)
        {
            if (peer.PeerId == _identity.PeerId || !IsCurrent(peer.PeerId, generation) ||
                _connections.ContainsKey(peer.PeerId) || _accepting.Contains(peer.PeerId))
                return [];
            return _routes.Candidates(peer);
        }
    }

    private async Task ReconnectKnownPeersAsync(CancellationToken ct)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        int[] backoffSeconds = [1, 4, 15, 60];
        var backoff = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var generation = Generation; // Snapshot before reading possibly soon-to-be-deleted rows.
            await Parallel.ForEachAsync(_peers.GetAll(), options, async (peer, token) =>
            {
                var routes = RoutesFor(peer, generation);
                if (routes.Length == 0) return;
                if (string.CompareOrdinal(_identity.PeerId, peer.PeerId) > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
                foreach (var route in routes)
                {
                    lock (_gate)
                    {
                        if (!IsCurrent(peer.PeerId, generation) || _connections.ContainsKey(peer.PeerId) ||
                            _accepting.Contains(peer.PeerId)) break;
                        if (_routes.IsRejected(peer.PeerId, route.Remote)) continue;
                    }
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    PeerConnection? connection = null;
                    try
                    {
                        connection = await DialAsync(route.Remote.Address.ToString(), route.Remote.Port, peer.PeerId, generation,
                            deadline.Token, route.LocalAddress).ConfigureAwait(false);
                        // Bound the handshake too: a saved endpoint may now host something else.
                        if (await connection.Authentication.WaitAsync(deadline.Token).ConfigureAwait(false)) break;
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                    }
                    finally
                    {
                        if (connection is not null && !connection.Authentication.IsCompletedSuccessfully)
                            await connection.DisposeAsync().ConfigureAwait(false);
                    }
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
            sockets = _sockets.Keys.ToArray();
        foreach (var connection in sockets)
            connection.Close();
        try { await Task.WhenAll(_acceptTask, _reconnectTask, _discoveryTask, _mappingTask).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        foreach (var connection in sockets)
            await connection.DisposeAsync().ConfigureAwait(false);
        // A confirmed deletion may still be committing when the window closes.
        // Let it finish before ChatAppService disposes the shared database.
        await _forgetGate.WaitAsync().ConfigureAwait(false);
        _forgetGate.Release();
        await _portMapper.DisposeAsync().ConfigureAwait(false);
        _retryWakeup.Dispose();
        _startupCancellation.Dispose();
        _shutdown.Dispose();
    }
}
