using System.Net;
using System.Net.Sockets;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;

namespace SimpleChat.Tests;

// Drive Receive directly, so stale socket callbacks and crossed invitations can
// be delivered in a deterministic order without racing an OS receive loop.
public sealed class LiveMediaCoordinatorTests
{
    [Fact]
    public async Task ReplacedSocketCannotAcceptOrCancelNewInvitation()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var old = await SocketIdentity.Create("peer", ct);
        await using var next = await SocketIdentity.Create("peer", ct);
        var devices = new Devices();
        var media = new LiveMediaService(devices);
        var shown = Gate<bool>();
        var canceled = Gate<bool>();
        var late = Gate<bool>();
        media.ConfirmAsync = (_, token) =>
        {
            token.Register(() => canceled.TrySetResult(true));
            shown.TrySetResult(true);
            return late.Task;
        };
        try
        {
            media.Attach(old.Peer);
            media.Receive(old.Peer, Signal(Guid.NewGuid(), LiveSignal.Offer));
            await shown.Task.WaitAsync(ct);
            media.Attach(next.Peer);
            await canceled.Task.WaitAsync(ct);
            media.Detach(old.Peer);
            Assert.True(media.Available("peer"));
            await media.StartAsync("peer", LiveKind.Screen).WaitAsync(ct);
            var id = media.State("peer", LiveKind.Screen).SessionId;
            late.SetResult(true);
            media.Receive(old.Peer, Signal(id, LiveSignal.Accept));
            media.Receive(old.Peer, Signal(id, LiveSignal.End));
            media.Receive(next.Peer, Signal(id, LiveSignal.Accept, LiveKind.Voice));
            Assert.Equal(LivePhase.Outgoing, media.State("peer", LiveKind.Screen).Phase);
            media.Receive(next.Peer, Signal(id, LiveSignal.End));
            media.Receive(next.Peer, Signal(id, LiveSignal.Offer));
            Assert.Equal(LivePhase.Idle, media.State("peer", LiveKind.Screen).Phase);
            Assert.Equal(0, devices.Opened);
        }
        finally { await media.ShutdownAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task CrossedOfferRequiresANewDecisionAndBusyOfferCannotBeReplayed()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var a = await SocketIdentity.Create("a", ct);
        await using var b = await SocketIdentity.Create("b", ct);
        var devices = new Devices();
        var media = new LiveMediaService(devices);
        var shown = Gate<LiveInvite>();
        var answer = Gate<bool>();
        int invites = 0;
        media.ConfirmAsync = (invite, token) =>
        {
            Interlocked.Increment(ref invites);
            shown.TrySetResult(invite);
            return answer.Task.WaitAsync(token);
        };
        try
        {
            media.Attach(a.Peer);
            media.Attach(b.Peer);
            await media.StartAsync("a", LiveKind.Screen).WaitAsync(ct);
            var original = media.State("a", LiveKind.Screen).SessionId;
            var busy = Guid.NewGuid();
            media.Receive(b.Peer, Signal(busy, LiveSignal.Offer));
            // These sort before/after any v4 UUID respectively.
            var first = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var last = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            media.Receive(a.Peer, Signal(last, LiveSignal.Offer));
            Assert.Equal(original, media.State("a", LiveKind.Screen).SessionId);
            media.Receive(a.Peer, Signal(first, LiveSignal.Offer));
            Assert.Equal("a", (await shown.Task.WaitAsync(ct)).PeerId);
            media.Receive(a.Peer, Signal(first, LiveSignal.Offer));
            media.Receive(a.Peer, Signal(original, LiveSignal.Accept));
            media.Receive(a.Peer, Signal(first, LiveSignal.Accept)); // incoming cannot accept itself
            Assert.Equal(new(first, LivePhase.Incoming, false, ControlPhase.Off), media.State("a", LiveKind.Screen));
            await media.StopAsync("a", LiveKind.Screen).WaitAsync(ct);
            media.Receive(b.Peer, Signal(busy, LiveSignal.Offer));
            media.Receive(a.Peer, Signal(last, LiveSignal.Offer));
            Assert.Equal(LivePhase.Idle, media.State("a", LiveKind.Screen).Phase);
            Assert.Equal(LivePhase.Idle, media.State("b", LiveKind.Screen).Phase);
            Assert.Equal(1, invites);
            Assert.Equal(0, devices.Opened);
        }
        finally { await media.ShutdownAsync().WaitAsync(ct); }
    }

    [Fact]
    public async Task DeviceFailureFreesOnlyTheAffectedSlotAndReportsTheError()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var socket = await SocketIdentity.Create("peer", ct);
        var devices = new Devices();
        var media = new LiveMediaService(devices);
        var error = Gate<string>();
        media.Notice += (_, message) => error.TrySetResult(message);
        try
        {
            media.Attach(socket.Peer);
            await media.StartAsync("peer", LiveKind.Screen).WaitAsync(ct);
            await media.StartAsync("peer", LiveKind.Voice).WaitAsync(ct);
            media.Receive(socket.Peer, Signal(media.State("peer", LiveKind.Voice).SessionId, LiveSignal.Accept, LiveKind.Voice));
            Assert.Contains("No microphone", await error.Task.WaitAsync(ct));
            Assert.Equal(LivePhase.Idle, media.State("peer", LiveKind.Voice).Phase);
            Assert.Equal(LivePhase.Outgoing, media.State("peer", LiveKind.Screen).Phase);
            Assert.True(media.Available("peer"));
            Assert.Equal(1, devices.Opened);
        }
        finally { await media.ShutdownAsync().WaitAsync(ct); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnansweredOfferExpiresEvenIfDialogIgnoresCancellation(bool incoming)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        await using var socket = await SocketIdentity.Create("peer", ct);
        var devices = new Devices();
        var media = new LiveMediaService(devices, TimeSpan.FromMilliseconds(200));
        var answer = Gate<bool>();
        var expired = Gate<string>();
        media.ConfirmAsync = (_, _) => answer.Task;
        media.Notice += (_, message) => expired.TrySetResult(message);
        try
        {
            media.Attach(socket.Peer);
            if (incoming) media.Receive(socket.Peer, Signal(Guid.NewGuid(), LiveSignal.Offer, LiveKind.Voice));
            else await media.StartAsync("peer", LiveKind.Voice).WaitAsync(ct);
            Assert.Contains("timed out", await expired.Task.WaitAsync(ct));
            answer.SetResult(true);
            Assert.Equal(LivePhase.Idle, media.State("peer", LiveKind.Voice).Phase);
            Assert.True(media.Available("peer"));
            Assert.Equal(0, devices.Opened);
        }
        finally { await media.ShutdownAsync().WaitAsync(ct); }
    }

    private static LiveSignalMessage Signal(Guid id, LiveSignal signal, LiveKind kind = LiveKind.Screen) =>
        new() { SessionId = id, Signal = signal, Kind = kind };

    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Devices : ILiveMediaDevices
    {
        public bool IsSupported => true;
        internal int Opened;
        public ILiveScreenDevice CreateScreen() { Interlocked.Increment(ref Opened); throw new IOException("No screen."); }
        public ILiveVoiceDevice CreateVoice() { Interlocked.Increment(ref Opened); throw new IOException("No microphone."); }
    }

    private sealed record SocketIdentity(PeerConnection Peer, TcpClient Other) : IAsyncDisposable
    {
        internal static async Task<SocketIdentity> Create(string id, CancellationToken ct)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var other = new TcpClient();
            await other.ConnectAsync((IPEndPoint)listener.LocalEndpoint, ct);
            var peer = new PeerConnection(await listener.AcceptTcpClientAsync(ct), true) { SupportsLiveMedia = true };
            peer.MarkAuthenticated(id, id);
            return new(peer, other);
        }

        public async ValueTask DisposeAsync()
        {
            Other.Dispose();
            await Peer.DisposeAsync();
        }
    }
}
