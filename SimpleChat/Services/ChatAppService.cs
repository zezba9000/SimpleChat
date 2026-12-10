using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Services;

public sealed class ChatAppService : IAsyncDisposable
{
    private readonly AppDatabase _db;
    private readonly LocalIdentityStore _identityStore;
    private readonly ConcurrentDictionary<(PeerConnection, string), IncomingFile> _incomingFiles = new();
    private readonly ConcurrentDictionary<PeerConnection, OutboxDelivery> _deliveries = new();
    private readonly ConcurrentDictionary<PeerConnection, DirectFileTransfers> _direct = new();
    private readonly OutboxFiles _outboxFiles;
    private readonly object _queueGate = new();
    private readonly Dictionary<string, CancellationTokenSource> _chatLifetimes = new();
    private readonly string _filesDirectory;
    private readonly VoiceSettings _voiceSettings;

    public ChatAppService(string? databasePath = null, bool enablePortMapping = true, bool enableLanDiscovery = true)
        : this(databasePath, enablePortMapping, enableLanDiscovery, null) { }

    internal ChatAppService(string? databasePath, bool enablePortMapping, bool enableLanDiscovery,
        ILiveMediaDevices? devices, IVoicePlatform? voicePlatform = null)
    {
        var dbPath = databasePath ?? AppDatabase.DefaultDatabasePath;
        _db = new AppDatabase(dbPath);
        _voiceSettings = new VoiceSettings(_db, voicePlatform ?? new WindowsVoicePlatform());
        devices ??= new DesktopLiveMediaDevices(_voiceSettings);
        Peers = new KnownPeerStore(_db);
        History = new MessageHistory(_db);
        _identityStore = new LocalIdentityStore(_db);
        Identity = _identityStore.GetOrCreate();
        Connections = new ConnectionManager(Peers, Identity, enablePortMapping ? new PortMapper() : null,
            enableLanDiscovery ? new LanDiscovery() : null, devices.IsSupported);
        LiveMedia = new LiveMediaService(devices);

        var dataDir = Path.GetDirectoryName(Path.GetFullPath(dbPath))!;
        _filesDirectory = Path.Combine(dataDir, "files");
        _outboxFiles = new OutboxFiles(Path.Combine(dataDir, "outbox"), Identity.PeerId);
        _outboxFiles.CleanAbandoned(History);
        Directory.CreateDirectory(_filesDirectory);
        IncomingFile.CleanAbandoned(_filesDirectory);
        CleanDeletedChatInboxFiles();

        Connections.MessageReceived += OnMessageReceived;
        Connections.IncomingConnection += (s, e) => IncomingConnection?.Invoke(this, e);
        Connections.PeerConnected += (_, connection) =>
        {
            if (connection.SupportsLiveMedia)
                LiveMedia.Attach(connection);
            if (connection.SupportsDirectFiles)
                _direct[connection] = new DirectFileTransfers(connection, (offer, ct) =>
                    ChooseDirectFileDestinationAsync?.Invoke(offer, ct) ?? Task.FromResult<DirectFileDestination?>(null),
                    (offer, saved) => DirectFileReceiveFinished?.Invoke(this, (offer, saved)));
            var delivery = new OutboxDelivery(connection, History, _outboxFiles,
                (peer, id) => MessageSent?.Invoke(this, (peer, id)));
            _deliveries[connection] = delivery;
            delivery.Start();
            PeerConnected?.Invoke(this, connection);
        };
        Connections.PeerDisconnected += (_, connection) =>
        {
            if (connection.SupportsLiveMedia)
                LiveMedia.Detach(connection);
            foreach (var key in _incomingFiles.Keys.Where(k => k.Item1 == connection))
                if (_incomingFiles.TryRemove(key, out var transfer))
                    transfer.Dispose();
            _ = RetireAsync(connection);
            if (_direct.TryGetValue(connection, out var direct))
                _ = RetireDirectAsync(connection, direct);
            PeerDisconnected?.Invoke(this, connection);
        };
    }

    public LocalIdentity Identity { get; }
    public Task SetDisplayNameAsync(string? value) => Task.Run(() => _identityStore.UpdateDisplayName(value));
    public KnownPeerStore Peers { get; }
    public MessageHistory History { get; }
    public ConnectionManager Connections { get; }
    public LiveMediaService LiveMedia { get; }
    internal IVoiceSettings VoiceSettings => _voiceSettings;

    public event EventHandler<IncomingConnectionRequest>? IncomingConnection;
    public event EventHandler<PeerConnection>? PeerConnected;
    public event EventHandler<PeerConnection>? PeerDisconnected;
    public event EventHandler<ChatMessage>? MessageAdded;
    public event EventHandler<(string PeerId, string MessageId)>? MessageSent;
    public event EventHandler<string>? MessageDeleted;

    public Func<DirectFileOffer, CancellationToken, Task<DirectFileDestination?>>? ChooseDirectFileDestinationAsync { get; set; }
    public event EventHandler<(DirectFileOffer Offer, bool Saved)>? DirectFileReceiveFinished;

    public bool CanSendDirectFile(string peerId) => Connections.GetConnection(peerId) is { SupportsDirectFiles: true } peer
        && !peer.ClosedToken.IsCancellationRequested && _direct.ContainsKey(peer);

    // Deliberately separate from SendFileAsync: there is no durable message, spool or retry.
    public Task<bool> SendDirectFileAsync(string peerId, string path, CancellationToken ct = default, Action? onAccepted = null)
    {
        var peer = Connections.GetConnection(peerId);
        if (peer is null || peer.ClosedToken.IsCancellationRequested)
            throw new InvalidOperationException("The peer must be online to receive a one-time file.");
        if (!_direct.TryGetValue(peer, out var session))
            throw new InvalidOperationException("This peer does not support one-time file transfers.");
        return session.SendAsync(path, ct, onAccepted);
    }

    public Task StartAsync(CancellationToken ct = default) => Connections.StartAsync(ct);

    public Task SendTextAsync(string peerId, string text)
    {
        var lifetime = ChatLifetime(peerId);
        Queue(new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Text,
            Body = text,
            CreatedUtc = DateTimeOffset.UtcNow
        }, lifetime);
        return Task.CompletedTask;
    }

    public Task SendImageAsync(string peerId, byte[] data, string mimeType)
    {
        var lifetime = ChatLifetime(peerId);
        var encoded = Convert.ToBase64String(data);
        Queue(new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Image,
            Body = $"data:{mimeType};base64,{encoded}",
            CreatedUtc = DateTimeOffset.UtcNow
        }, lifetime);
        return Task.CompletedTask;
    }

    public async Task SendFileAsync(string peerId, string filePath, CancellationToken ct = default)
    {
        using var staging = CancellationTokenSource.CreateLinkedTokenSource(ChatLifetime(peerId), ct);
        staging.Token.ThrowIfCancellationRequested();
        var fileName = Path.GetFileName(filePath);
        var messageId = Guid.NewGuid().ToString("N");

        var message = new ChatMessage
        {
            Id = messageId,
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.File,
            FilePath = _outboxFiles.Snapshot(peerId, messageId),
            FileName = fileName,
            Body = fileName,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        await _outboxFiles.StageAsync(peerId, messageId, filePath, () => Persist(message, staging.Token), staging.Token).ConfigureAwait(false);
        PublishQueued(message);
    }

    private CancellationToken ChatLifetime(string peerId)
    {
        lock (_queueGate)
        {
            if (!_chatLifetimes.TryGetValue(peerId, out var source))
            {
                if (Peers.WasForgotten(peerId))
                    throw new InvalidOperationException("This chat has been deleted.");
                _chatLifetimes[peerId] = source = new();
            }
            return source.Token;
        }
    }

    private void Queue(ChatMessage message, CancellationToken lifetime)
    {
        Persist(message, lifetime);
        PublishQueued(message);
    }

    private void Persist(ChatMessage message, CancellationToken lifetime)
    {
        lock (_queueGate)
        {
            lifetime.ThrowIfCancellationRequested();
            History.Enqueue(message);
        }
    }

    private void PublishQueued(ChatMessage message)
    {
        MessageAdded?.Invoke(this, message);
        WakePeer(message.PeerId);
    }

    private void WakePeer(string peerId)
    {
        if (Connections.GetConnection(peerId) is { } connection && _deliveries.TryGetValue(connection, out var delivery))
            delivery.Wake();
    }

    public Stream OpenAttachment(string messageId, string peerId)
    {
        var message = History.GetMessage(messageId, peerId) ?? throw new FileNotFoundException("The message was deleted.");
        if (message.Type == ChatMessageType.Image && message.Body is { } data)
        {
            const string separator = ";base64,";
            var split = data.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (split < 0) throw new InvalidDataException("This image has no saved data.");
            return new MemoryStream(Convert.FromBase64String(data[(split + separator.Length)..]), writable: false);
        }
        if (message.Type != ChatMessageType.File)
            throw new InvalidOperationException("This message has no attachment.");
        if (message.Direction == MessageDirection.Outbound)
        {
            try { return _outboxFiles.Open(peerId, messageId); }
            catch (IOException ex) when (!message.IsPending && ex is (FileNotFoundException or DirectoryNotFoundException))
            {
                // Older versions discarded sent snapshots and kept only the original path.
            }
        }
        if (message.FilePath is null || !File.Exists(message.FilePath))
            throw new FileNotFoundException("This file is no longer available on this device.");
        return new FileStream(message.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public Task DeleteMessageAsync(string messageId, string peerId, bool forPeer)
    {
        RemoveMessage(messageId, peerId, forPeer ? History.DeleteForEveryone : History.DeleteMessage);
        if (forPeer) WakePeer(peerId);
        return Task.CompletedTask;
    }

    private void RemoveMessage(string messageId, string peerId, Func<string, string, bool> remove)
    {
        lock (_queueGate)
        {
            var old = History.GetMessage(messageId, peerId);
            if (!remove(messageId, peerId) || old is null) return;
            RemoveAttachment(old);
        }
        MessageDeleted?.Invoke(this, messageId);
    }

    private void RemoveAttachment(ChatMessage message)
    {
        if (message.Type != ChatMessageType.File) return;
        try
        {
            if (message.Direction == MessageDirection.Outbound)
                _outboxFiles.Remove(message.PeerId, message.Id); // Never remove a sender's original.
            else if (message.FilePath is { } path)
                RemoveManagedInboxFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The history change already committed. A locked file must not
            // prevent the UI notification or the deletion from reaching the peer.
            System.Diagnostics.Trace.TraceWarning("Could not remove chat attachment: {0}", ex.Message);
        }
    }

    private void RemoveManagedInboxFile(string path)
    {
        // Never unlink a separate export or a legacy path outside the managed inbox.
        if (!string.IsNullOrWhiteSpace(path) && !path.Contains('\0') &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), _filesDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            File.Delete(path);
    }

    private void CleanDeletedChatInboxFiles()
    {
        var completed = new List<string>();
        foreach (var path in History.GetDeletedChatInboxFiles())
        {
            try
            {
                RemoveManagedInboxFile(path);
                completed.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Chat file cleanup will be retried: {0}", ex.Message);
            }
        }
        if (completed.Count != 0) History.CompleteInboxCleanup(completed);
    }

    public void ClearHistory(string? peerId = null, bool forEveryone = false)
    {
        if (forEveryone) ArgumentNullException.ThrowIfNull(peerId);
        lock (_queueGate)
        {
            var files = History.GetFiles(peerId);
            if (peerId is null)
                History.ClearAll();
            else if (forEveryone)
                History.ClearForEveryone(peerId);
            else
                History.ClearForPeer(peerId);
            foreach (var message in files)
                RemoveAttachment(message);
        }
        if (forEveryone) WakePeer(peerId!);
    }

    public Task DeleteChatAsync(string peerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        return Connections.ForgetPeerAsync(peerId, () =>
        {
            IReadOnlyList<ChatMessage> snapshots;
            lock (_queueGate)
            {
                snapshots = History.DeleteConversation(peerId);
                // A staged file (or image being encoded) must not enter the
                // outbox even if the same peer is subsequently re-invited.
                if (_chatLifetimes.Remove(peerId, out var lifetime))
                {
                    lifetime.Cancel();
                    lifetime.Dispose();
                }
            }
            foreach (var snapshot in snapshots)
                RemoveAttachment(snapshot);
            try { CleanDeletedChatInboxFiles(); }
            catch (SqliteException ex)
            {
                // The chat is already gone. Its durable cleanup entries can be
                // drained on restart even if SQLite is temporarily unavailable.
                System.Diagnostics.Trace.TraceWarning("Chat file cleanup will be retried: {0}", ex.Message);
            }
        });
    }

    private void OnMessageReceived(object? sender, (PeerConnection Connection, ProtocolMessage Message) args)
    {
        var (connection, message) = args;
        var peerId = connection.RemotePeerId;
        if (peerId is null)
            return;

        if (message is LiveMessage live)
        {
            LiveMedia.Receive(connection, live);
            return;
        }
        if (_direct.TryGetValue(connection, out var direct) && direct.Handle(message))
            return;
        switch (message)
        {
            case MessageReceipt receipt:
                if (_deliveries.TryGetValue(connection, out var delivery))
                    delivery.ReceivedReceipt(receipt.MessageId);
                break;
            case DeleteReceiptMessage deleteReceipt:
                if (connection.SupportsDeleteReceipts && _deliveries.TryGetValue(connection, out var session))
                    session.ReceivedReceipt(deleteReceipt.MessageId, deletion: true);
                break;
            case HistoryOffer offer when connection.SupportsHistorySync:
                ValidateIds(offer.Ids);
                var missing = History.MissingFromOffer(peerId, offer);
                if (offer.Deletions)
                {
                    foreach (var id in missing)
                        RemoveMessage(id, peerId, History.ApplyRemoteDeletion);
                }
                else if (missing.Length != 0)
                    connection.RequestHistory(missing);
                break;
            case HistoryRequest request when connection.SupportsHistorySync:
                ValidateIds(request.Ids);
                if (History.RequeueRequested(peerId, request.Ids)) WakePeer(peerId);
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
                RemoveMessage(delete.MessageId, peerId, History.ApplyRemoteDeletion);
                if (connection.SupportsDeleteReceipts)
                    connection.TryQueueDeleteReceipt(delete.MessageId);
                break;
        }
    }

    private static void ValidateIds(string[]? ids)
    {
        if (ids is null || ids.Length > HistoryOffer.PageSize || ids.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Invalid history sync page.");
    }

    private void StoreReceived(PeerConnection peer, ChatMessage message)
    {
        bool inserted = false;
        try { lock (_queueGate) inserted = History.TryInsertReceived(message); }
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

    private async Task RetireDirectAsync(PeerConnection connection, DirectFileTransfers session)
    {
        try { await session.StopAsync().ConfigureAwait(false); }
        finally { _direct.TryRemove(connection, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        await _voiceSettings.DisposeAsync().ConfigureAwait(false);
        await Connections.DisposeAsync().ConfigureAwait(false);
        await LiveMedia.ShutdownAsync().ConfigureAwait(false);
        await Task.WhenAll(_direct.Values.Select(s => s.StopAsync())).ConfigureAwait(false);
        await Task.WhenAll(_deliveries.Values.Select(s => s.Completion)).ConfigureAwait(false);
        lock (_queueGate)
        {
            foreach (var source in _chatLifetimes.Values)
            {
                source.Cancel();
                source.Dispose();
            }
            _chatLifetimes.Clear();
        }
        _db.Dispose();
    }
}
