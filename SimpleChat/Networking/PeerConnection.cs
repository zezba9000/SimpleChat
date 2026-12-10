using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using SimpleChat.Models;

namespace SimpleChat.Networking;

public sealed class PeerConnection : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<(ProtocolMessage Frame, TaskCompletionSource? Written)> _sendQueue =
        Channel.CreateUnbounded<(ProtocolMessage, TaskCompletionSource?)>();
    private int _queuedDirectFrames;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private AesCipher? _cipher;
    private readonly TaskCompletionSource<bool> _authentication = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _runTask;
    private int _closed;

    public PeerConnection(TcpClient client, bool isInbound)
    {
        _client = client;
        // A powered-off peer or a DHCP change need not send FIN. Detect an
        // idle half-open socket so it can't reject the real peer as a duplicate
        // forever. Use the OS probes; no new application frames are required.
        try
        {
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
        { /* older kernels may only support their default probe interval */ }
        _stream = client.GetStream();
        IsInbound = isInbound;
        RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
        LocalEndPoint = client.Client.LocalEndPoint as IPEndPoint;
    }

    public bool IsInbound { get; }
    public IPEndPoint? RemoteEndPoint { get; }
    internal IPEndPoint? LocalEndPoint { get; }
    public string? RemotePeerId { get; private set; }
    public string? RemoteDisplayName { get; private set; }
    public bool IsAuthenticated { get; private set; }
    public bool IsConnected => _client.Connected;
    internal bool SupportsReceipts { get; set; }
    internal bool SupportsDeleteReceipts { get; set; }
    internal bool SupportsHistorySync { get; set; }
    public bool SupportsDirectFiles { get; internal set; }
    public bool SupportsLiveMedia { get; internal set; }
    internal CancellationToken ClosedToken => _cts.Token;
    internal Task<bool> Authentication => _authentication.Task;
    internal string? AuthenticationFailure { get; set; }

    public event EventHandler<ProtocolMessage>? MessageReceived;
    public event EventHandler? Disconnected;

    internal void EnableEncryption(byte[] sessionKey) => _cipher = new AesCipher(sessionKey);

    internal void MarkAuthenticated(string peerId, string displayName)
    {
        RemotePeerId = peerId;
        RemoteDisplayName = displayName;
        IsAuthenticated = true;
    }

    internal void Start(Func<CancellationToken, Task<bool>> handshake)
    {
        _runTask = Task.Run(async () =>
        {
            Task? sendLoop = null;
            try
            {
                if (!await handshake(_cts.Token).ConfigureAwait(false))
                    return;

                _authentication.TrySetResult(true);
                sendLoop = SendLoopAsync();
                await ReceiveLoopAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Invalid handshake, cancellation or transport loss ends only this socket.
            }
            finally
            {
                Close();
                if (sendLoop is not null)
                    await sendLoop.ConfigureAwait(false);
                _authentication.TrySetResult(false);
                Disconnected?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    // A stale saved endpoint can belong to a different service. Only a small
    // identity frame is expected here; authenticated chat frames remain unrestricted.
    internal Task<ProtocolMessage?> ReadHandshakeAsync(CancellationToken ct) =>
        MessageFramer.ReadFrameAsync(_stream, _cipher, ct, maxPayloadBytes: 64 * 1024);

    public async Task SendAsync(ProtocolMessage message, CancellationToken ct = default)
    {
        CheckCapabilities(message);
        await _sendQueue.Writer.WriteAsync((message, null), ct).ConfigureAwait(false);
    }

    // Caller has at most one outstanding credit per direction. The socket
    // writer owns the entire frame; canceling an offer cannot truncate it.
    internal Task QueueDirectFile(DirectFileMessage message)
    {
        CheckCapabilities(message);
        // Even a peer sending offers without reading the declines cannot
        // grow the socket queue. Normal stop-and-wait needs only two slots,
        // plus crossing cancellation/results and the next offer.
        if (Interlocked.Increment(ref _queuedDirectFrames) > 8)
        {
            Interlocked.Decrement(ref _queuedDirectFrames);
            Close();
            throw new IOException("Too many outstanding direct file frames.");
        }
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_sendQueue.Writer.TryWrite((message, written)))
        {
            Interlocked.Decrement(ref _queuedDirectFrames);
            throw new IOException("The peer has disconnected.");
        }
        return written.Task;
    }

    private void CheckCapabilities(ProtocolMessage message)
    {
        if (message is DirectFileMessage && (!IsAuthenticated || !SupportsDirectFiles))
            throw new InvalidOperationException("The peer has not negotiated direct file transfers.");
        if (message is LiveMessage && (!IsAuthenticated || !SupportsLiveMedia))
            throw new InvalidOperationException("The peer has not negotiated live media.");
    }

    // The receive loop must keep reading while the send loop flushes receipts.
    // If already closed, the sender retries the same message on the next session.
    internal void TryQueueReceipt(string id) => _sendQueue.Writer.TryWrite((new MessageReceipt { MessageId = id }, null));
    internal void TryQueueDeleteReceipt(string id) => _sendQueue.Writer.TryWrite((new DeleteReceiptMessage { MessageId = id }, null));
    internal void RequestHistory(string[] ids) => _sendQueue.Writer.TryWrite((new HistoryRequest { Ids = ids }, null));

    public async Task SendImmediateAsync(ProtocolMessage message, CancellationToken ct = default)
    {
        if (!IsAuthenticated && message is not (AuthHelloMessage or AuthAcceptMessage or AuthDenyMessage))
            throw new InvalidOperationException("The peer has not completed the connection handshake.");
        CheckCapabilities(message);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await MessageFramer.WriteFrameAsync(_stream, message, _cipher, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var (message, written) in _sendQueue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await SendImmediateAsync(message, _cts.Token).ConfigureAwait(false);
                if (written is not null)
                {
                    Interlocked.Decrement(ref _queuedDirectFrames);
                    written.TrySetResult();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            Close();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            var message = await MessageFramer.ReadFrameAsync(_stream, _cipher, _cts.Token).ConfigureAwait(false);
            switch (message)
            {
                case null or AuthHelloMessage or AuthAcceptMessage or AuthDenyMessage:
                case DirectFileMessage when !SupportsDirectFiles:
                case LiveMessage when !SupportsLiveMedia:
                    return;
                case PingMessage ping:
                    await SendAsync(new PongMessage { TimestampUtcTicks = ping.TimestampUtcTicks }).ConfigureAwait(false);
                    break;
                default:
                    MessageReceived?.Invoke(this, message);
                    break;
            }
        }
    }

    internal void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        _sendQueue.Writer.TryComplete();
        try { _cts.Cancel(); }
        catch (AggregateException ex) { System.Diagnostics.Trace.TraceWarning("Canceling peer work: {0}", ex.GetType().Name); }
        finally { _client.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        if (_runTask is not null)
            await _runTask.ConfigureAwait(false);
    }
}
