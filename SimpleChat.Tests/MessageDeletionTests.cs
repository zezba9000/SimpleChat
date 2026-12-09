using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public class MessageDeletionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedDeletionAndClearRemoveManagedFilesButKeepOriginalAndDownload(bool clearHistory)
    {
        var root = Directory.CreateTempSubdirectory("SimpleChatDelete-");
        var aliceDb = Path.Combine(root.FullName, "alice", "chat.db");
        var bobDb = Path.Combine(root.FullName, "bob", "chat.db");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            await using var a = new ChatAppService(aliceDb, enablePortMapping: false, enableLanDiscovery: false);
            await using var b = new ChatAppService(bobDb, enablePortMapping: false, enableLanDiscovery: false);
            b.IncomingConnection += (_, request) => request.Decision.TrySetResult(true);
            var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            a.PeerConnected += (_, _) => connected.TrySetResult();
            await Task.WhenAll(a.StartAsync(ct), b.StartAsync(ct));
            await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, ct);
            await connected.Task.WaitAsync(ct);

            var imageReceived = NextMessage(b, ChatMessageType.Image);
            await a.SendImageAsync(b.Identity.PeerId, [1, 2, 3], "image/png");
            var image = await imageReceived.WaitAsync(ct);
            await a.DeleteMessageAsync(image.Id, b.Identity.PeerId, forPeer: false);

            var fileReceived = NextMessage(b, ChatMessageType.File);
            var source = Path.Combine(root.FullName, "sample.bin");
            await File.WriteAllBytesAsync(source, new byte[180_000], ct); // multiple chunks
            await a.SendFileAsync(b.Identity.PeerId, source, ct);
            var sent = Assert.Single(a.History.GetForPeer(b.Identity.PeerId));
            // SendFileAsync now accepts into the durable outbox. Test deletion
            // of a delivered file, not cancellation of a still-queued one.
            var received = await fileReceived.WaitAsync(ct);
            Assert.Equal(sent.Id, received.Id);
            var download = Path.Combine(root.FullName, "my-download.bin");
            await using (var originalBytes = b.OpenAttachment(sent.Id, a.Identity.PeerId))
            await using (var saved = File.Create(download))
                await originalBytes.CopyToAsync(saved, ct);
            var removed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.MessageDeleted += (_, id) => { if (id == sent.Id) removed.TrySetResult(id); };
            if (clearHistory)
                a.ClearHistory(b.Identity.PeerId, forEveryone: true);
            else
                await a.DeleteMessageAsync(sent.Id, b.Identity.PeerId, forPeer: true);

            Assert.Equal(sent.Id, await removed.Task.WaitAsync(ct));
            Assert.Empty(a.History.GetForPeer(b.Identity.PeerId));
            if (clearHistory)
            {
                while (a.History.GetNextPendingDeletion(b.Identity.PeerId) is not null) await Task.Delay(10, ct);
                Assert.Empty(b.History.GetForPeer(a.Identity.PeerId)); // includes privately hidden outbound image
            }
            else
                Assert.Equal(image.Id, Assert.Single(b.History.GetForPeer(a.Identity.PeerId)).Id);
            Assert.True(File.Exists(source));
            Assert.Equal(await File.ReadAllBytesAsync(source, ct), await File.ReadAllBytesAsync(download, ct));
            Assert.False(File.Exists(sent.FilePath));
            Assert.False(File.Exists(received.FilePath));
        }
        finally
        {
            foreach (var path in new[] { aliceDb, bobDb })
            {
                using var pool = new SqliteConnection($"Data Source={path}");
                SqliteConnection.ClearPool(pool);
            }
            root.Delete(true);
        }
    }

    private static Task<ChatMessage> NextMessage(ChatAppService app, ChatMessageType type)
    {
        var received = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MessageAdded += (_, message) =>
        {
            if (message.Type == type)
                received.TrySetResult(message);
        };
        return received.Task;
    }
}
