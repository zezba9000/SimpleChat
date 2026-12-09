using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Persistence;

namespace SimpleChat.Services;

// One FIFO consumer per authenticated connection. The channel is only a wakeup;
// SQLite is the queue, including while no connection or process is running.
internal sealed class OutboxDelivery(PeerConnection peer, MessageHistory history, OutboxFiles files,
    Action<string, string> sent)
{
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private sealed record Receipt(string Id, bool Deletion, TaskCompletionSource Stored);
    private volatile Receipt? _waiting;

    public Task Completion { get; private set; } = Task.CompletedTask;
    public void Start() { Wake(); Completion = Task.Run(RunAsync); }
    public void Wake() => _wake.Writer.TryWrite(true);
    public void ReceivedReceipt(string id, bool deletion = false)
    {
        if (_waiting is { } receipt && receipt.Id == id && receipt.Deletion == deletion)
            receipt.Stored.TrySetResult();
    }

    private async Task SendAndConfirmAsync(string id, bool deletion, Func<Task> write, CancellationToken ct)
    {
        var receipt = (deletion ? peer.SupportsDeleteReceipts : peer.SupportsReceipts)
            ? new Receipt(id, deletion, new(TaskCreationOptions.RunContinuationsAsynchronously)) : null;
        _waiting = receipt;
        try
        {
            await write().ConfigureAwait(false);
            if (receipt is not null)
                await receipt.Stored.Task.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        }
        finally { _waiting = null; }
    }

    private async Task RunAsync()
    {
        var ct = peer.ClosedToken;
        var peerId = peer.RemotePeerId!;
        // Old peers understand DeleteMessage but cannot confirm it. Send each
        // deletion once this session; keep it durable for reconnect / upgrade.
        string? legacyCursor = null;
        // After queued work, compare acknowledged deletes, then acknowledged
        // outbound IDs, once per connection. New sends can run between pages.
        int inventoryPhase = peer.SupportsHistorySync ? 0 : 2;
        long inventoryCursor = 0;
        try
        {
            await foreach (var _ in _wake.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                while (!ct.IsCancellationRequested)
                {
                    if (history.GetNextPendingDeletion(peerId, legacyCursor) is { } id)
                    {
                        await SendAndConfirmAsync(id, true, () => peer.SendImmediateAsync(
                            new DeleteMessage { MessageId = id }, ct), ct).ConfigureAwait(false);
                        if (peer.SupportsDeleteReceipts)
                            history.MarkDeletionSynced(id, peerId);
                        else
                            legacyCursor = id;
                        continue;
                    }
                    var message = history.GetNextPending(peerId);
                    if (message is null)
                    {
                        if (inventoryPhase == 2) break;
                        var deletions = inventoryPhase == 0;
                        var page = history.GetOffer(peerId, deletions, inventoryCursor);
                        if (page.Ids.Length > 0)
                            await peer.SendImmediateAsync(new HistoryOffer { Deletions = deletions, Ids = page.Ids }, ct).ConfigureAwait(false);
                        if (page.Ids.Length < HistoryOffer.PageSize) { inventoryPhase++; inventoryCursor = 0; }
                        else inventoryCursor = page.Cursor;
                        continue;
                    }
                    try { await SendAndConfirmAsync(message.Id, false, () => WriteAsync(message, ct), ct).ConfigureAwait(false); }
                    catch (FileNotFoundException) when (history.GetMessage(message.Id, peerId) is null)
                    { continue; } // Canceled after selecting the row but before opening the file.
                    if (history.MarkSent(message.Id, peerId, peer.SupportsHistorySync))
                        sent(peerId, message.Id);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or
            UnauthorizedAccessException or System.Net.Sockets.SocketException or Microsoft.Data.Sqlite.SqliteException)
        {
            // An uncertain write is still pending. Never send another frame on a
            // possibly partial stream; the next connection retries the same ID.
            System.Diagnostics.Trace.TraceWarning("Outbox delivery interrupted ({0}); remaining items stay queued.", ex.GetType().Name);
            peer.Close();
        }
    }

    private async Task WriteAsync(ChatMessage message, CancellationToken ct)
    {
        switch (message.Type)
        {
            case ChatMessageType.Text:
                await peer.SendImmediateAsync(new TextMessage { MessageId = message.Id, Text = message.Body!,
                    CreatedUtc = message.CreatedUtc }, ct).ConfigureAwait(false);
                break;
            case ChatMessageType.Image:
                var data = message.Body!;
                var split = data.IndexOf(";base64,", StringComparison.Ordinal);
                await peer.SendImmediateAsync(new ImageMessage { MessageId = message.Id, MimeType = data[5..split],
                    DataBase64 = data[(split + 8)..], CreatedUtc = message.CreatedUtc }, ct).ConfigureAwait(false);
                break;
            case ChatMessageType.File:
                await using (var stream = files.Open(message.PeerId, message.Id))
                {
                    var transfer = Guid.NewGuid().ToString("N"); // fresh partial transfer, same logical message
                    await peer.SendImmediateAsync(new FileStartMessage { TransferId = transfer, MessageId = message.Id,
                        FileName = message.FileName!, FileSize = stream.Length, CreatedUtc = message.CreatedUtc }, ct).ConfigureAwait(false);
                    var buffer = new byte[64 * 1024];
                    var sequence = 0;
                    int count;
                    while ((count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                    {
                        await peer.SendImmediateAsync(new FileChunkMessage { TransferId = transfer, Sequence = sequence++,
                            DataBase64 = Convert.ToBase64String(buffer, 0, count) }, ct).ConfigureAwait(false);
                    }
                    await peer.SendImmediateAsync(new FileEndMessage { TransferId = transfer }, ct).ConfigureAwait(false);
                }
                break;
        }
    }
}

internal sealed class OutboxFiles(string directory, string profileId)
{
    private readonly string _prefix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profileId))) + "-";
    public string Snapshot(string peerId, string id) => Path.Combine(directory,
        _prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{peerId.Length}:{peerId}{id}"))));

    public async Task StageAsync(string peerId, string id, string source, Action enqueue, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        await using var input = File.OpenRead(source);
        var path = Snapshot(peerId, id);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await input.CopyToAsync(output, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
            enqueue(); // Keep the staging handle open until the row is durable.
        }
        catch { Remove(peerId, id); throw; }
    }

    public FileStream Open(string peerId, string id) => new(Snapshot(peerId, id), FileMode.Open,
        FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    // Keep sent as well as queued snapshots: the sender can export exactly
    // what was sent, even if the original was moved, deleted, or edited.
    public void CleanAbandoned(MessageHistory history)
    {
        if (!Directory.Exists(directory)) return;
        HashSet<string> Referenced() => history.GetFiles().Where(m => m.Direction == MessageDirection.Outbound)
            .Select(m => Snapshot(m.PeerId, m.Id)).ToHashSet();
        try
        {
            var retained = Referenced();
            foreach (var path in Directory.EnumerateFiles(directory, _prefix + "*").Where(p => !retained.Contains(p)))
            {
                try
                {
                    // Skip files still being staged or transmitted by another instance.
                    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        if (Referenced().Contains(path)) continue;
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Remove(string peerId, string id)
    {
        try { File.Delete(Snapshot(peerId, id)); }
        catch (DirectoryNotFoundException) { }
    }
}
