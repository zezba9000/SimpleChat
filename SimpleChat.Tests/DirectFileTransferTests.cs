using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class DirectFileTransferTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatOneTime-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private CancellationToken Ct => _deadline.Token;
    private string PathFor(string name) => Path.Combine(_root.FullName, name);
    private ChatAppService Open(string profile) =>
        new(PathFor(Path.Combine(profile, "chat.db")), enablePortMapping: false, enableLanDiscovery: false);

    private async Task Pair(ChatAppService a, ChatAppService b)
    {
        b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
        if (a.Peers.IsKnown(b.Identity.PeerId) == false)
            await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
        while (!a.CanSendDirectFile(b.Identity.PeerId) || !b.CanSendDirectFile(a.Identity.PeerId))
            await Task.Delay(10, Ct);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(530117)]
    public async Task ConsentAllowsOnlyTheSelectedCopyAndNoReplayAcrossRestart(int length)
    {
        var source = PathFor("offered.bin");
        var target = PathFor("chosen-destination.dat");
        var bytes = new byte[length];
        new Random(17).NextBytes(bytes);
        await File.WriteAllBytesAsync(source, bytes, Ct);
        await File.WriteAllTextAsync(target, "previous contents", Ct);
        int offers = 0;
        await using (var a = Open("a"))
        await using (var b = Open("b"))
        {
            var offered = new TaskCompletionSource<DirectFileOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
            var accept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int payloadFrames = 0;
            b.Connections.MessageReceived += (_, e) =>
            {
                if (e.Message is DirectFileChunkMessage or DirectFileEndMessage) Interlocked.Increment(ref payloadFrames);
            };
            b.ChooseDirectFileDestinationAsync = async (offer, ct) =>
            {
                Interlocked.Increment(ref offers);
                offered.TrySetResult(offer);
                await accept.Task.WaitAsync(ct);
                return DirectFileDestinationFactory.ForPath(target);
            };
            await Pair(a, b);
            var send = a.SendDirectFileAsync(b.Identity.PeerId, source, Ct);
            var info = await offered.Task.WaitAsync(Ct);
            Assert.Equal((a.Identity.PeerId, a.Identity.DisplayName, "offered.bin", (long)length),
                (info.PeerId, info.DisplayName, info.FileName, info.FileSize));
            Assert.False(send.IsCompleted);
            Assert.Equal("previous contents", await File.ReadAllTextAsync(target, Ct));
            // A consent dialog is not a network read lock. A regular message
            // (including its storage receipt) must get through while it is open.
            await a.SendTextAsync(b.Identity.PeerId, "still chatting");
            while (a.History.GetNextPending(b.Identity.PeerId) != null)
                await Task.Delay(10, Ct);
            Assert.Equal("still chatting", Assert.Single(b.History.GetForPeer(a.Identity.PeerId)).Body);
            Assert.Equal(0, Volatile.Read(ref payloadFrames));
            accept.SetResult();
            Assert.True(await send.WaitAsync(Ct));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(target, Ct));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source, Ct));
            Assert.Equal("still chatting", Assert.Single(a.History.GetForPeer(b.Identity.PeerId)).Body);
            Assert.Equal("still chatting", Assert.Single(b.History.GetForPeer(a.Identity.PeerId)).Body);
        }

        await using var a2 = Open("a");
        await using var b2 = Open("b");
        b2.ChooseDirectFileDestinationAsync = (_, _) =>
        {
            Interlocked.Increment(ref offers);
            return Task.FromResult<DirectFileDestination?>(null);
        };
        await Pair(a2, b2);
        await a2.SendTextAsync(b2.Identity.PeerId, "after restart");
        while (a2.History.GetNextPending(b2.Identity.PeerId) != null)
            await Task.Delay(10, Ct);
        Assert.Equal(1, offers);
        Assert.Empty(a2.History.GetFiles());
        Assert.Empty(b2.History.GetFiles());
        foreach (var profile in new[] { "a", "b" })
            foreach (var folder in new[] { "files", "outbox" })
            {
                var store = PathFor(Path.Combine(profile, folder));
                Assert.False(Directory.Exists(store) && Directory.EnumerateFiles(store).Any());
            }
    }

    [Fact]
    public async Task DeclineOrDisconnectLeavesNoEntryAndDoesNotBlockLaterTransfers()
    {
        await using var a = Open("a");
        await using var b = Open("b");
        await Pair(a, b);
        var source = PathFor("offer.txt");
        await File.WriteAllTextAsync(source, "original", Ct);
        // No handler (or a picker returning null) is a decline, never implicit consent.
        Assert.False(await a.SendDirectFileAsync(b.Identity.PeerId, source, Ct).WaitAsync(Ct));
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dismissed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.ChooseDirectFileDestinationAsync = async (_, ct) =>
        {
            shown.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { dismissed.SetResult(); }
            return null;
        };
        var interrupted = a.SendDirectFileAsync(b.Identity.PeerId, source, Ct);
        await shown.Task.WaitAsync(Ct);
        a.Connections.GetConnection(b.Identity.PeerId)!.Close();
        await dismissed.Task.WaitAsync(Ct);
        await AssertUnsuccessful(interrupted);
        Assert.Empty(a.History.GetForPeer(b.Identity.PeerId));
        Assert.Empty(b.History.GetForPeer(a.Identity.PeerId));
        Assert.Empty(_root.GetFiles("*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DestinationFailureIsNotReportedAsADeclineAndTheConnectionRemainsUsable()
    {
        await using var a = Open("a");
        await using var b = Open("b");
        await Pair(a, b);
        var source = PathFor("offered.txt");
        await File.WriteAllTextAsync(source, "source contents", Ct);
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.DirectFileReceiveFinished += (_, result) => failed.TrySetResult(!result.Saved);
        b.ChooseDirectFileDestinationAsync = (_, _) => throw new IOException("Destination unavailable");
        await Assert.ThrowsAsync<IOException>(() => a.SendDirectFileAsync(b.Identity.PeerId, source, Ct));
        Assert.True(await failed.Task.WaitAsync(Ct));
        b.ChooseDirectFileDestinationAsync = (_, _) =>
            Task.FromResult<DirectFileDestination?>(DirectFileDestinationFactory.ForPath(PathFor("retry.txt")));
        Assert.True(await a.SendDirectFileAsync(b.Identity.PeerId, source, Ct));
        Assert.Equal("source contents", await File.ReadAllTextAsync(PathFor("retry.txt"), Ct));
        Assert.Empty(a.History.GetForPeer(b.Identity.PeerId));
        Assert.Empty(b.History.GetForPeer(a.Identity.PeerId));
    }

    [Fact]
    public async Task SimultaneousTransfersHaveIndependentDestinationsAndNoChatItems()
    {
        await using var a = Open("a");
        await using var b = Open("b");
        await Pair(a, b);
        string x = PathFor("x"), y = PathFor("y");
        await File.WriteAllBytesAsync(x, new byte[200000], Ct);
        await File.WriteAllTextAsync(y, "other direction", Ct);
        a.ChooseDirectFileDestinationAsync = (_, _) => Task.FromResult<DirectFileDestination?>(DirectFileDestinationFactory.ForPath(PathFor("y-copy")));
        b.ChooseDirectFileDestinationAsync = (_, _) => Task.FromResult<DirectFileDestination?>(DirectFileDestinationFactory.ForPath(PathFor("x-copy")));
        var results = await Task.WhenAll(a.SendDirectFileAsync(b.Identity.PeerId, x, Ct),
            b.SendDirectFileAsync(a.Identity.PeerId, y, Ct)).WaitAsync(Ct);
        Assert.All(results, Assert.True);
        Assert.Equal(await File.ReadAllBytesAsync(x, Ct), await File.ReadAllBytesAsync(PathFor("x-copy"), Ct));
        Assert.Equal("other direction", await File.ReadAllTextAsync(PathFor("y-copy"), Ct));
        Assert.Empty(a.History.GetForPeer(b.Identity.PeerId));
        Assert.Empty(b.History.GetForPeer(a.Identity.PeerId));
    }

    [Fact]
    public async Task DisconnectAfterFirstChunkPreservesChosenFileAndDiscardsPartial()
    {
        await using var b = Open("b");
        var target = PathFor("keep-original.txt");
        await File.WriteAllTextAsync(target, "previous contents", Ct);
        b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        b.ChooseDirectFileDestinationAsync = (_, _) =>
            Task.FromResult<DirectFileDestination?>(DirectFileDestinationFactory.ForPath(target));
        await b.StartAsync(Ct);
        const string peer = "simulated-sender";
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(IPAddress.Loopback, b.Connections.LocalPort, Ct);
            var stream = socket.GetStream();
            var key = AesCipher.GenerateKey();
            var cipher = new AesCipher(key);
            await MessageFramer.WriteFrameAsync(stream, new AuthHelloMessage
            {
                AppVersion = AppRelease.Version,
                PeerId = peer, DisplayName = "Sender", SupportsDirectFiles = true,
                SessionKeyBase64 = Convert.ToBase64String(key)
            }, null, Ct);
            Assert.True(Assert.IsType<AuthAcceptMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, Ct)).SupportsDirectFiles);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileOfferMessage
                { TransferId = 1, FileName = "offer.txt", FileSize = 10 }, cipher, Ct);
            Assert.Equal(0L, Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, Ct)).Offset);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileChunkMessage
                { TransferId = 1, Offset = 0, Data = [1, 2, 3] }, cipher, Ct);
            Assert.Equal(3L, Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, Ct)).Offset);
            Assert.Equal("previous contents", await File.ReadAllTextAsync(target, Ct));
        }
        while (b.Connections.GetConnection(peer) != null || _root.GetFiles("*.part").Length != 0)
            await Task.Delay(10, Ct);
        Assert.Equal("previous contents", await File.ReadAllTextAsync(target, Ct));
        Assert.Empty(b.History.GetForPeer(peer));
    }

    [Fact]
    public async Task UnavailableDirectFileSendDoesNotQueueOrTransmitAttachment()
    {
        await using var a = Open("a");
        const string peer = "no-direct-files";
        var source = PathFor("local.txt");
        await File.WriteAllTextAsync(source, "mine", Ct);
        Assert.False(a.CanSendDirectFile(peer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendDirectFileAsync(peer, source, Ct));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await a.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Ct);
        using var socket = await listener.AcceptTcpClientAsync(Ct);
        var stream = socket.GetStream();
        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, Ct));
        var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
        await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
            { PeerId = peer, DisplayName = peer, AppVersion = AppRelease.Version }, cipher, Ct);
        while (a.Connections.GetConnection(peer) == null) await Task.Delay(10, Ct);
        Assert.False(a.CanSendDirectFile(peer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendDirectFileAsync(peer, source, Ct));
        await MessageFramer.WriteFrameAsync(stream, new PingMessage(), cipher, Ct);
        Assert.IsType<PongMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, Ct)); // No file frames before pong.
        Assert.Empty(a.History.GetForPeer(peer));
    }

    private async Task AssertUnsuccessful(Task<bool> transfer)
    {
        try { Assert.False(await transfer.WaitAsync(Ct)); }
        catch (Exception ex) when (!Ct.IsCancellationRequested && ex is (IOException or OperationCanceledException or SocketException)) { }
    }

    public void Dispose()
    {
        _deadline.Dispose();
        foreach (var db in _root.GetFiles("chat.db", SearchOption.AllDirectories))
        {
            using var pool = new SqliteConnection($"Data Source={db.FullName}");
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(true);
    }
}
