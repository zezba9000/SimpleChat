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

    public ChatAppService(string? databasePath = null)
    {
        var dbPath = databasePath ?? AppDatabase.DefaultDatabasePath;
        _db = new AppDatabase(dbPath);
        Peers = new KnownPeerStore(_db);
        History = new MessageHistory(_db);
        Identity = new LocalIdentityStore(_db).GetOrCreate();
        Connections = new ConnectionManager(Peers, Identity);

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
        History.Insert(message);
        MessageAdded?.Invoke(this, message);

        var connection = Connections.GetConnection(peerId);
        if (connection is not null)
        {
            await connection.SendAsync(new TextMessage
            {
                MessageId = message.Id,
                Text = text,
                CreatedUtc = message.CreatedUtc
            }).ConfigureAwait(false);
        }
    }

    public async Task SendImageAsync(string peerId, byte[] data, string mimeType)
    {
        var message = new ChatMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            PeerId = peerId,
            Direction = MessageDirection.Outbound,
            Type = ChatMessageType.Image,
            Body = $"data:{mimeType};base64,{Convert.ToBase64String(data)}",
            CreatedUtc = DateTimeOffset.UtcNow
        };
        History.Insert(message);
        MessageAdded?.Invoke(this, message);

        var connection = Connections.GetConnection(peerId);
        if (connection is not null)
        {
            await connection.SendAsync(new ImageMessage
            {
                MessageId = message.Id,
                MimeType = mimeType,
                DataBase64 = Convert.ToBase64String(data),
                CreatedUtc = message.CreatedUtc
            }).ConfigureAwait(false);
        }
    }

    public async Task SendFileAsync(string peerId, string filePath, CancellationToken ct = default)
    {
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
        History.Insert(message);
        MessageAdded?.Invoke(this, message);

        var connection = Connections.GetConnection(peerId);
        if (connection is null)
            return;

        await connection.SendAsync(new FileStartMessage
        {
            TransferId = transferId,
            MessageId = messageId,
            FileName = fileName,
            FileSize = fileInfo.Length,
            CreatedUtc = message.CreatedUtc
        }).ConfigureAwait(false);

        const int chunkSize = 64 * 1024;
        var buffer = new byte[chunkSize];
        await using var fs = File.OpenRead(filePath);
        var sequence = 0;
        int read;
        while ((read = await fs.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false)) > 0)
        {
            var chunk = buffer.AsSpan(0, read).ToArray();
            await connection.SendAsync(new FileChunkMessage
            {
                TransferId = transferId,
                Sequence = sequence++,
                DataBase64 = Convert.ToBase64String(chunk)
            }).ConfigureAwait(false);
        }

        await connection.SendAsync(new FileEndMessage { TransferId = transferId }).ConfigureAwait(false);
    }

    public async Task DeleteMessageAsync(string messageId, string peerId, bool forPeer)
    {
        History.DeleteMessage(messageId);
        MessageDeleted?.Invoke(this, messageId);

        if (forPeer)
        {
            var connection = Connections.GetConnection(peerId);
            if (connection is not null)
                await connection.SendAsync(new DeleteMessage { MessageId = messageId }).ConfigureAwait(false);
        }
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
                History.DeleteMessage(delete.MessageId);
                MessageDeleted?.Invoke(this, delete.MessageId);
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
