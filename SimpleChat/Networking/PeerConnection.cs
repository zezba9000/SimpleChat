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
    private readonly Channel<ProtocolMessage> _sendQueue = Channel.CreateUnbounded<ProtocolMessage>();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private AesCipher? _cipher;
    private Task? _receiveLoop;
    private Task? _sendLoop;
    private bool _encryptionEnabled;

    public PeerConnection(TcpClient client, bool isInbound)
    {
        _client = client;
        _stream = client.GetStream();
        IsInbound = isInbound;
        RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint;
    }

    public bool IsInbound { get; }
    public IPEndPoint? RemoteEndPoint { get; }
    public string? RemotePeerId { get; private set; }
    public string? RemoteDisplayName { get; private set; }
    public bool IsAuthenticated { get; private set; }
    public bool IsConnected => _client.Connected;

    public event EventHandler<ProtocolMessage>? MessageReceived;
    public event EventHandler? Disconnected;
    public event EventHandler<AuthHelloMessage>? AuthHelloReceived;

    public void EnableEncryption(byte[] sessionKey)
    {
        _cipher = new AesCipher(sessionKey);
        _encryptionEnabled = true;
    }

    public void MarkAuthenticated(string peerId, string displayName)
    {
        RemotePeerId = peerId;
        RemoteDisplayName = displayName;
        IsAuthenticated = true;
    }

    public void Start()
    {
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _sendLoop = Task.Run(SendLoopAsync);
    }

    public async Task SendAsync(ProtocolMessage message, CancellationToken ct = default)
    {
        await _sendQueue.Writer.WriteAsync(message, ct).ConfigureAwait(false);
    }

    public async Task SendImmediateAsync(ProtocolMessage message, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cipher = _encryptionEnabled ? _cipher : null;
            await MessageFramer.WriteFrameAsync(_stream, message, cipher, ct).ConfigureAwait(false);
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
            await foreach (var message in _sendQueue.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    var cipher = _encryptionEnabled ? _cipher : null;
                    await MessageFramer.WriteFrameAsync(_stream, message, cipher, _cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            await CloseInternalAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var cipher = _encryptionEnabled ? _cipher : null;
                var message = await MessageFramer.ReadFrameAsync(_stream, cipher, _cts.Token).ConfigureAwait(false);
                if (message is null)
                    break;

                switch (message)
                {
                    case AuthHelloMessage hello:
                        AuthHelloReceived?.Invoke(this, hello);
                        break;
                    case PingMessage ping:
                        await SendAsync(new PongMessage { TimestampUtcTicks = ping.TimestampUtcTicks }).ConfigureAwait(false);
                        break;
                    default:
                        MessageReceived?.Invoke(this, message);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Connection dropped
        }
        finally
        {
            await CloseInternalAsync().ConfigureAwait(false);
        }
    }

    private async Task CloseInternalAsync()
    {
        _sendQueue.Writer.TryComplete();
        try { _cts.Cancel(); } catch { /* ignore */ }
        try { _stream.Close(); } catch { /* ignore */ }
        try { _client.Close(); } catch { /* ignore */ }
        Disconnected?.Invoke(this, EventArgs.Empty);
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _sendQueue.Writer.TryComplete();
        _cts.Cancel();
        if (_receiveLoop is not null)
            try { await _receiveLoop.ConfigureAwait(false); } catch { /* ignore */ }
        if (_sendLoop is not null)
            try { await _sendLoop.ConfigureAwait(false); } catch { /* ignore */ }
        _stream.Dispose();
        _client.Dispose();
        _cts.Dispose();
        _writeLock.Dispose();
    }
}
