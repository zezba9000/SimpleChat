using System.Collections.Concurrent;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Services;

public sealed class ChatAppService : IAsyncDisposable
{
    private readonly AppDatabase _db;
    private readonly ConcurrentDictionary<string, IncomingFileTransfer> _incomingFiles = new();
    private readonly string _filesDirectory;

    public ChatAppService(string? databasePath = null, bool enablePortMapping = true)
    {
        var dbPath = databasePath ?? AppDatabase.DefaultDatabasePath;
        _db = new AppDatabase(dbPath);
        Peers = new KnownPeerStore(_db);
        History = new MessageHistory(_db);
        Identity = new LocalIdentityStore(_db).GetOrCreate();
        Connections = new ConnectionManager(Peers, Identity, enablePortMapping);

        var dataDir = Path.GetDirectoryName(dbPath)
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SimpleChat");
        _filesDirectory = Path.Combine(dataDir, "files");
        Directory.CreateDirectory(_filesDirectory);

        Connections.MessageReceived += OnMessageReceived;
        Connections.IncomingConnection += (s, e) => IncomingConnection?.Invoke(this, e);
        Connections.PeerConnected += (s, e) => PeerConnected?.Invoke(this, e);
        Connections.PeerDisconnected += (s, e) => PeerDisconnected?.Invoke(this, e);
    }

    public LocalIdentity Identity { get; }
    public KnownPeerStore Peers { get; }
    public MessageHistory History { get; }
    public ConnectionManager Connections { get; }

    public event EventHandler<IncomingConnectionRequest>? IncomingConnection;
    public event EventHandler<PeerConnection>? PeerConnected;
    public event EventHandler<PeerConnection>? PeerDisconnected;
    public event EventHandler<ChatMessage>? MessageAdded;
    public event EventHandler<string>? MessageDeleted;

    public Task StartAsync(CancellationToken ct = default) => Connections.StartAsync(ct);

    public async Task SendTextAsync(string peerId, string text)
    {
        var message = new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Text,
            Body = text,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        await RequireConnection(peerId).SendImmediateAsync(new TextMessage
        {
            MessageId = message.Id,
            Text = text,
            CreatedUtc = message.CreatedUtc
        }).ConfigureAwait(false);
        History.Insert(message);
        MessageAdded?.Invoke(this, message);
    }

    public async Task SendImageAsync(string peerId, byte[] data, string mimeType)
    {
        var connection = RequireConnection(peerId);
        var encoded = Convert.ToBase64String(data);
        var message = new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Image,
            Body = $"data:{mimeType};base64,{encoded}",
            CreatedUtc = DateTimeOffset.UtcNow
        };
        await connection.SendImmediateAsync(new ImageMessage
        {
            MessageId = message.Id,
            MimeType = mimeType,
            DataBase64 = encoded,
            CreatedUtc = message.CreatedUtc
        }).ConfigureAwait(false);
        History.Insert(message);
        MessageAdded?.Invoke(this, message);
    }

    public async Task SendFileAsync(string peerId, string filePath, CancellationToken ct = default)
    {
        var connection = RequireConnection(peerId);
        var fileName = Path.GetFileName(filePath);
        var fileInfo = new FileInfo(filePath);
        var transferId = Guid.NewGuid().ToString("N");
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
        await using var fs = File.OpenRead(filePath);
        await connection.SendImmediateAsync(new FileStartMessage
        {
            TransferId = transferId,
            MessageId = messageId,
            FileName = fileName,
            FileSize = fileInfo.Length,
            CreatedUtc = message.CreatedUtc
        }, ct).ConfigureAwait(false);

        const int chunkSize = 64 * 1024;
        var buffer = new byte[chunkSize];
        var sequence = 0;
        int read;
        while ((read = await fs.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false)) > 0)
        {
            await connection.SendImmediateAsync(new FileChunkMessage
            {
                TransferId = transferId,
                Sequence = sequence++,
                DataBase64 = Convert.ToBase64String(buffer, 0, read)
            }, ct).ConfigureAwait(false);
        }

        // Make the bubble (and its delete action) available only once FileEnd
        // is on the wire, so a deletion can't overtake an unfinished transfer.
        await connection.SendImmediateAsync(new FileEndMessage { TransferId = transferId }, ct).ConfigureAwait(false);
        History.Insert(message);
        MessageAdded?.Invoke(this, message);
    }

    public async Task DeleteMessageAsync(string messageId, string peerId, bool forPeer)
    {
        // Keep the local copy if the peer disconnects before the request can be sent.
        if (forPeer)
            await RequireConnection(peerId).SendImmediateAsync(new DeleteMessage { MessageId = messageId }).ConfigureAwait(false);

        DeleteLocal(messageId, peerId);
    }

    private PeerConnection RequireConnection(string peerId) =>
        Connections.GetConnection(peerId) is { IsConnected: true, IsAuthenticated: true } peer
            ? peer : throw new InvalidOperationException("The peer is offline.");

    private void DeleteLocal(string messageId, string peerId)
    {
        if (History.DeleteMessage(messageId, peerId))
            MessageDeleted?.Invoke(this, messageId);
    }

    public void ClearHistory(string? peerId = null)
    {
        if (peerId is null)
            History.ClearAll();
        else
            History.ClearForPeer(peerId);
    }

    private void OnMessageReceived(object? sender, (PeerConnection Connection, ProtocolMessage Message) args)
    {
        var (connection, message) = args;
        var peerId = connection.RemotePeerId;
        if (peerId is null)
            return;

        switch (message)
        {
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
                History.Insert(chat);
                MessageAdded?.Invoke(this, chat);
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
                History.Insert(chat);
                MessageAdded?.Invoke(this, chat);
                break;
            }
            case FileStartMessage start:
            {
                var safeName = Path.GetFileName(start.FileName);
                var dest = Path.Combine(_filesDirectory, $"{start.MessageId}_{safeName}");
                _incomingFiles[start.TransferId] = new IncomingFileTransfer(start.MessageId, dest, safeName, start.CreatedUtc, peerId);
                break;
            }
            case FileChunkMessage chunk:
            {
                if (_incomingFiles.TryGetValue(chunk.TransferId, out var transfer))
                {
                    var bytes = Convert.FromBase64String(chunk.DataBase64);
                    using var fs = new FileStream(transfer.Path, FileMode.Append, FileAccess.Write, FileShare.None);
                    fs.Write(bytes);
                }
                break;
            }
            case FileEndMessage end:
            {
                if (_incomingFiles.TryRemove(end.TransferId, out var transfer))
                {
                    var chat = new ChatMessage
                    {
                        Id = transfer.MessageId,
                        PeerId = transfer.PeerId,
                        Direction = MessageDirection.Inbound,
                        Type = ChatMessageType.File,
                        FilePath = transfer.Path,
                        FileName = transfer.FileName,
                        Body = transfer.FileName,
                        CreatedUtc = transfer.CreatedUtc
                    };
                    History.Insert(chat);
                    MessageAdded?.Invoke(this, chat);
                }
                break;
            }
            case DeleteMessage delete:
                DeleteLocal(delete.MessageId, peerId);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Connections.DisposeAsync().ConfigureAwait(false);
        _db.Dispose();
    }

    private sealed record IncomingFileTransfer(
        string MessageId,
        string Path,
        string FileName,
        DateTimeOffset CreatedUtc,
        string PeerId);
}
