using System.Collections.Concurrent;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Services;

public sealed class ChatAppService : IAsyncDisposable
{
    private readonly AppDatabase _db;
    private readonly ConcurrentDictionary<(PeerConnection, string), IncomingFile> _incomingFiles = new();
    private readonly ConcurrentDictionary<PeerConnection, OutboxDelivery> _deliveries = new();
    private readonly OutboxFiles _outboxFiles;
    private readonly object _queueGate = new();
    private readonly string _filesDirectory;

    public ChatAppService(string? databasePath = null, bool enablePortMapping = true, bool enableLanDiscovery = true)
    {
        var dbPath = databasePath ?? AppDatabase.DefaultDatabasePath;
        _db = new AppDatabase(dbPath);
        Peers = new KnownPeerStore(_db);
        History = new MessageHistory(_db);
        Identity = new LocalIdentityStore(_db).GetOrCreate();
        Connections = new ConnectionManager(Peers, Identity, enablePortMapping, enableLanDiscovery);

        var dataDir = Path.GetDirectoryName(dbPath)
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleChat");
        _filesDirectory = Path.Combine(dataDir, "files");
        _outboxFiles = new OutboxFiles(Path.Combine(dataDir, "outbox"), Identity.PeerId);
        _outboxFiles.CleanAbandoned(History);
        Directory.CreateDirectory(_filesDirectory);
        IncomingFile.CleanAbandoned(_filesDirectory);

        Connections.MessageReceived += OnMessageReceived;
        Connections.IncomingConnection += (s, e) => IncomingConnection?.Invoke(this, e);
        Connections.PeerConnected += (_, connection) =>
        {
            var delivery = new OutboxDelivery(connection, History, _outboxFiles,
                (peer, id) => MessageSent?.Invoke(this, (peer, id)));
            _deliveries[connection] = delivery;
            delivery.Start();
            PeerConnected?.Invoke(this, connection);
        };
        Connections.PeerDisconnected += (_, connection) =>
        {
            foreach (var key in _incomingFiles.Keys.Where(k => k.Item1 == connection))
                if (_incomingFiles.TryRemove(key, out var transfer))
                    transfer.Dispose();
            _ = RetireAsync(connection);
            PeerDisconnected?.Invoke(this, connection);
        };
    }

    public LocalIdentity Identity { get; }
    public KnownPeerStore Peers { get; }
    public MessageHistory History { get; }
    public ConnectionManager Connections { get; }

    public event EventHandler<IncomingConnectionRequest>? IncomingConnection;
    public event EventHandler<PeerConnection>? PeerConnected;
    public event EventHandler<PeerConnection>? PeerDisconnected;
    public event EventHandler<ChatMessage>? MessageAdded;
    public event EventHandler<(string PeerId, string MessageId)>? MessageSent;
    public event EventHandler<string>? MessageDeleted;

    public Task StartAsync(CancellationToken ct = default) => Connections.StartAsync(ct);

    public Task SendTextAsync(string peerId, string text)
    {
        Queue(new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Text,
            Body = text,
            CreatedUtc = DateTimeOffset.UtcNow
        });
        return Task.CompletedTask;
    }

    public Task SendImageAsync(string peerId, byte[] data, string mimeType)
    {
        var encoded = Convert.ToBase64String(data);
        Queue(new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Image,
            Body = $"data:{mimeType};base64,{encoded}",
            CreatedUtc = DateTimeOffset.UtcNow
        });
        return Task.CompletedTask;
    }

    public async Task SendFileAsync(string peerId, string filePath, CancellationToken ct = default)
    {
        var fileName = Path.GetFileName(filePath);
        var messageId = Guid.NewGuid().ToString("N");

        var message = new ChatMessage
        {
            Id = messageId,
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.File,
            FilePath = filePath,
            FileName = fileName,
            Body = fileName,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        await _outboxFiles.StageAsync(peerId, messageId, filePath, () => Persist(message), ct).ConfigureAwait(false);
        PublishQueued(message);
    }

    private void Queue(ChatMessage message)
    {
        Persist(message);
        PublishQueued(message);
    }

    private void Persist(ChatMessage message)
    {
        lock (_queueGate)
            History.Enqueue(message);
    }

    private void PublishQueued(ChatMessage message)
    {
        MessageAdded?.Invoke(this, message);
        if (Connections.GetConnection(message.PeerId) is { } connection && _deliveries.TryGetValue(connection, out var delivery))
            delivery.Wake();
    }

    public async Task DeleteMessageAsync(string messageId, string peerId, bool forPeer)
    {
        // Keep the local copy if the peer disconnects before the request can be sent.
        if (!forPeer)
            DeleteLocal(messageId, peerId);
        else if (Connections.GetConnection(peerId) is { } connection && _deliveries.TryGetValue(connection, out var delivery))
            await delivery.DeleteForEveryoneAsync(messageId, () => DeleteLocal(messageId, peerId)).ConfigureAwait(false);
        else
            throw new InvalidOperationException("The peer is offline.");
    }

    private void DeleteLocal(string messageId, string peerId)
    {
        lock (_queueGate)
        {
            if (!History.DeleteMessage(messageId, peerId))
                return;
            _outboxFiles.Remove(peerId, messageId);
        }
        MessageDeleted?.Invoke(this, messageId);
    }

    public void ClearHistory(string? peerId = null)
    {
        lock (_queueGate)
        {
            var files = History.GetPendingFiles(peerId);
            if (peerId is null)
                History.ClearAll();
            else
                History.ClearForPeer(peerId);
            foreach (var message in files)
                _outboxFiles.Remove(message.PeerId, message.Id);
        }
    }

    private void OnMessageReceived(object? sender, (PeerConnection Connection, ProtocolMessage Message) args)
    {
        var (connection, message) = args;
        var peerId = connection.RemotePeerId;
        if (peerId is null)
            return;

        switch (message)
        {
            case MessageReceipt receipt:
                if (_deliveries.TryGetValue(connection, out var delivery))
                    delivery.ReceivedReceipt(receipt.MessageId);
                break;
            case TextMessage text:
            {
                var chat = new ChatMessage
                {
                    Id = text.MessageId,
                    PeerId = peerId,
                    Direction = MessageDirection.Inbound,
                    Type = ChatMessageType.Text,
                    Body = text.Text,
                    CreatedUtc = text.CreatedUtc
                };
                StoreReceived(connection, chat);
                break;
            }
            case ImageMessage image:
            {
                var chat = new ChatMessage
                {
                    Id = image.MessageId,
                    PeerId = peerId,
                    Direction = MessageDirection.Inbound,
                    Type = ChatMessageType.Image,
                    Body = $"data:{image.MimeType};base64,{image.DataBase64}",
                    CreatedUtc = image.CreatedUtc
                };
                StoreReceived(connection, chat);
                break;
            }
            case FileStartMessage start:
            {
                var file = new IncomingFile(start, _filesDirectory, History.HasReceived(start.MessageId, peerId));
                if (!_incomingFiles.TryAdd((connection, start.TransferId), file))
                {
                    file.Dispose();
                    throw new InvalidDataException("Repeated file start.");
                }
                break;
            }
            case FileChunkMessage chunk:
            {
                if (!_incomingFiles.TryGetValue((connection, chunk.TransferId), out var transfer))
                    throw new InvalidDataException("Missing file start.");
                transfer.Append(chunk);
                break;
            }
            case FileEndMessage end:
            {
                if (!_incomingFiles.TryRemove((connection, end.TransferId), out var transfer))
                    throw new InvalidDataException("Missing file start.");
                using (transfer)
                {
                    if (transfer.Finish(peerId) is { } chat)
                        StoreReceived(connection, chat);
                    else
                        Acknowledge(connection, transfer.MessageId);
                }
                break;
            }
            case DeleteMessage delete:
                DeleteLocal(delete.MessageId, peerId);
                break;
        }
    }

    private void StoreReceived(PeerConnection peer, ChatMessage message)
    {
        bool inserted = false;
        try { inserted = History.TryInsertReceived(message); }
        finally
        {
            if (!inserted && message.FilePath is { } duplicateOrUncommittedFile)
                File.Delete(duplicateOrUncommittedFile);
        }
        Acknowledge(peer, message.Id);
        if (inserted)
            MessageAdded?.Invoke(this, message);
    }

    private static void Acknowledge(PeerConnection peer, string id)
    {
        if (peer.SupportsReceipts)
            peer.TryQueueReceipt(id);
    }

    private async Task RetireAsync(PeerConnection connection)
    {
        if (_deliveries.TryGetValue(connection, out var session))
        {
            try { await session.Completion.ConfigureAwait(false); }
            finally { _deliveries.TryRemove(connection, out _); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connections.DisposeAsync().ConfigureAwait(false);
        await Task.WhenAll(_deliveries.Values.Select(s => s.Completion)).ConfigureAwait(false);
        _db.Dispose();
    }
}
