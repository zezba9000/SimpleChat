using System.Net;
using System.Net.Sockets;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class DirectFileProtocolTests
{
    [Fact]
    public async Task ConsentDoesNotGrantCreditToOtherOffersOrPrematurePayloads()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accept = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var destination = new Destination();
        await using var session = await Session.Create(async (_, token) =>
        {
            shown.SetResult();
            await accept.Task.WaitAsync(token);
            return destination;
        }, ct);
        var transfers = session.Transfers;
        var offer = new DirectFileOfferMessage { TransferId = 1, FileSize = 3, FileName = "example" };
        Assert.True(transfers.Handle(offer));
        await shown.Task.WaitAsync(ct);
        Assert.False(transfers.Handle(new PongMessage()));
        Assert.Throws<InvalidDataException>(() => transfers.Handle(offer));
        var chunk = new DirectFileChunkMessage { TransferId = 1, Offset = 0, Data = [1, 2, 3] };
        Assert.Throws<InvalidDataException>(() => transfers.Handle(chunk));
        accept.SetResult();
        Assert.Equal(0L, (await session.Read<DirectFileReadyMessage>(ct)).Offset);
        Assert.Throws<InvalidDataException>(() => transfers.Handle(new DirectFileEndMessage { TransferId = 1 }));
        Assert.Throws<InvalidDataException>(() => transfers.Handle(new DirectFileChunkMessage
            { TransferId = 2, Offset = 0, Data = [1] }));
        Assert.Throws<InvalidDataException>(() => transfers.Handle(new DirectFileChunkMessage
            { TransferId = 1, Offset = 1, Data = [1] }));
        Assert.Throws<InvalidDataException>(() => transfers.Handle(new DirectFileChunkMessage
            { TransferId = 1, Offset = 0, Data = [1, 2, 3, 4] }));
        Assert.True(transfers.Handle(chunk));
        Assert.Equal(3L, (await session.Read<DirectFileReadyMessage>(ct)).Offset);
        Assert.True(transfers.Handle(new DirectFileEndMessage { TransferId = 1 }));
        Assert.True((await session.Read<DirectFileResultMessage>(ct)).Committed);
        Assert.True(destination.Disposed);
        Assert.Equal(new byte[] { 1, 2, 3 }, destination.Bytes.ToArray());
        Assert.Throws<InvalidDataException>(() => transfers.Handle(offer)); // No reuse on this socket.
    }

    [Fact]
    public async Task StopWaitsForCommitToExitBeforeDisposingDestination()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var destination = new Destination(async token =>
        {
            using var registration = token.Register(() => canceling.TrySetResult());
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            token.ThrowIfCancellationRequested();
        });
        await using var session = await Session.Create((_, _) => Task.FromResult<DirectFileDestination?>(destination), ct);
        session.Transfers.Handle(new DirectFileOfferMessage { TransferId = 1, FileName = "empty", FileSize = 0 });
        await session.Read<DirectFileReadyMessage>(ct);
        session.Transfers.Handle(new DirectFileEndMessage { TransferId = 1 });
        await entered.Task.WaitAsync(ct);
        var stop = session.Transfers.StopAsync();
        await canceling.Task.WaitAsync(ct);
        Assert.False(stop.IsCompleted);
        Assert.False(destination.Disposed);
        release.SetResult();
        await stop.WaitAsync(ct);
        Assert.True(destination.Disposed);
        Assert.False((await session.Read<DirectFileResultMessage>(ct)).Committed);
    }

    [Fact]
    public async Task CanceledOfferDrainsItsReplyBeforeNextSendAndSuccessWaitsForCommit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var ct = deadline.Token;
        await using var session = await Session.Create((_, _) => Task.FromResult<DirectFileDestination?>(null), ct);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, [1, 2, 3], ct);
            var first = session.Transfers.SendAsync(path, caller.Token);
            var firstId = (await session.Read<DirectFileOfferMessage>(ct)).TransferId;
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(ct));
            Assert.Equal(firstId, (await session.Read<DirectFileCancelMessage>(ct)).TransferId);
            // The first ready could already have been in flight when we canceled.
            session.Transfers.Handle(new DirectFileReadyMessage { TransferId = firstId, Offset = 0 });
            session.Transfers.Handle(new DirectFileResultMessage { TransferId = firstId, Committed = false });

            var second = session.Transfers.SendAsync(path, ct);
            var id = (await session.Read<DirectFileOfferMessage>(ct)).TransferId;
            Assert.True(id > firstId);
            Assert.Throws<InvalidDataException>(() =>
                session.Transfers.Handle(new DirectFileResultMessage { TransferId = id, Committed = true }));
            session.Transfers.Handle(new DirectFileReadyMessage { TransferId = id, Offset = 0 });
            Assert.Equal(new byte[] { 1, 2, 3 }, (await session.Read<DirectFileChunkMessage>(ct)).Data);
            session.Transfers.Handle(new DirectFileReadyMessage { TransferId = id, Offset = 3 });
            Assert.Equal(id, (await session.Read<DirectFileEndMessage>(ct)).TransferId);
            Assert.False(second.IsCompleted);
            session.Transfers.Handle(new DirectFileResultMessage { TransferId = id, Committed = true });
            Assert.True(await second.WaitAsync(ct));
        }
        finally { File.Delete(path); }
    }

    private sealed class Destination(Func<CancellationToken, Task>? commit = null) : DirectFileDestination
    {
        internal readonly MemoryStream Bytes = new();
        internal bool Disposed { get; private set; }
        public override Stream Stream => Bytes;
        public override Task CommitAsync(CancellationToken ct) => commit?.Invoke(ct) ?? Task.CompletedTask;
        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            Bytes.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    // Exercise Handle synchronously (the receive-loop contract), and observe
    // the actual serialized replies, without any UI or persistent service.
    private sealed class Session(TcpClient remote, PeerConnection peer, DirectFileTransfers transfers) : IAsyncDisposable
    {
        internal DirectFileTransfers Transfers => transfers;
        internal static async Task<Session> Create(Func<DirectFileOffer, CancellationToken, Task<DirectFileDestination?>> choose,
            CancellationToken ct)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var remote = new TcpClient();
            await remote.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            var peer = new PeerConnection(await listener.AcceptTcpClientAsync(ct), isInbound: true) { SupportsDirectFiles = true };
            peer.MarkAuthenticated("test", "Test");
            peer.Start(_ => Task.FromResult(true));
            return new(remote, peer, new(peer, choose));
        }

        internal async Task<T> Read<T>(CancellationToken ct) where T : ProtocolMessage =>
            Assert.IsType<T>(await MessageFramer.ReadFrameAsync(remote.GetStream(), null, ct));

        public async ValueTask DisposeAsync()
        {
            remote.Dispose();
            await peer.DisposeAsync();
            await transfers.StopAsync();
        }
    }
}
