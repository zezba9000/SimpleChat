using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia.Input;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;
using SkiaSharp;

namespace SimpleChat.Tests;

// Two real profiles and encrypted TCP sockets. Only the monitor, microphone,
// speakers and OS input are replaced, so this also runs without media hardware.
public sealed class LiveMediaIntegrationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatLive-");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private CancellationToken Ct => _deadline.Token;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScreenAndDuplexAudioAreIndependentAndControlRequiresItsOwnGrant(bool endScreenFirst)
    {
        var ad = new Devices();
        var bd = new Devices();
        await using var a = Profile("alice", ad);
        await using var b = Profile("bob", bd);
        var (aid, bid) = await Connect(a, b);
        Assert.True(a.LiveMedia.Available(bid) && b.LiveMedia.Available(aid));
        var voiceInvite = Gate<LiveInvite>();
        var voiceDecision = Gate<bool>();
        var controlInvite = Gate<LiveInvite>();
        var controlDecision = Gate<bool>();
        b.LiveMedia.ConfirmAsync = (invite, ct) =>
        {
            if (invite.Kind != LiveKind.Voice) return Task.FromResult(true);
            voiceInvite.TrySetResult(invite);
            return voiceDecision.Task.WaitAsync(ct);
        };
        a.LiveMedia.ConfirmAsync = (invite, ct) =>
        {
            controlInvite.TrySetResult(invite);
            return controlDecision.Task.WaitAsync(ct);
        };

        var call = a.LiveMedia.StartAsync(bid, LiveKind.Voice);
        Assert.Equal(aid, (await voiceInvite.Task.WaitAsync(Ct)).PeerId);
        Assert.Null(ad.Voice);
        Assert.Null(bd.Voice);
        voiceDecision.SetResult(true);
        await call.WaitAsync(Ct);
        await Until(() => ad.Voice?.Capture != null && bd.Voice?.Capture != null);
        var aliceAudio = Enumerable.Repeat((byte)42, LiveLimits.VoiceFrameBytes).ToArray();
        var bobAudio = Enumerable.Repeat((byte)81, LiveLimits.VoiceFrameBytes).ToArray();
        ad.Voice!.Capture!(aliceAudio);
        bd.Voice!.Capture!(bobAudio);
        await Until(() => ad.Voice.Heard.Any() && bd.Voice.Heard.Any());
        Assert.Equal(bobAudio, ad.Voice.Heard.First());
        Assert.Equal(aliceAudio, bd.Voice.Heard.First());
        Assert.Null(ad.Screen);
        Assert.Null(bd.Screen);

        var frame = Gate<(Guid, byte[])>();
        b.LiveMedia.ScreenFrame += (id, session, data) =>
        {
            if (id == aid) frame.TrySetResult((session, data));
        };
        await a.LiveMedia.StartAsync(bid, LiveKind.Screen).WaitAsync(Ct);
        var (sid, jpeg) = await frame.Task.WaitAsync(Ct);
        Assert.Equal(ad.Screen!.Jpeg, jpeg);
        Assert.Null(bd.Screen);
        var press = new RemoteInput(RemoteInputKind.KeyDown, Value: (int)PhysicalKey.A);
        Assert.False(b.LiveMedia.TrySendInput(aid, sid, press));
        var control = b.LiveMedia.RequestControlAsync(aid);
        Assert.True((await controlInvite.Task.WaitAsync(Ct)).IsControlRequest);
        Assert.False(b.LiveMedia.TrySendInput(aid, sid, press));
        Assert.Empty(ad.Screen.Inputs);
        controlDecision.SetResult(true);
        await control.WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Screen).Control == ControlPhase.Granted);
        Assert.True(b.LiveMedia.TrySendInput(aid, sid, press));
        await Until(() => ad.Screen.Inputs.Contains(press));
        await a.LiveMedia.ReleaseControlAsync(bid).WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Screen).Control == ControlPhase.Off && ad.Screen.Resets > 0);
        Assert.False(b.LiveMedia.TrySendInput(aid, sid, press));
        Assert.Equal(LivePhase.Active, a.LiveMedia.State(bid, LiveKind.Screen).Phase);

        var first = endScreenFirst ? LiveKind.Screen : LiveKind.Voice;
        var second = endScreenFirst ? LiveKind.Voice : LiveKind.Screen;
        await b.LiveMedia.StopAsync(aid, first).WaitAsync(Ct);
        await Until(() => a.LiveMedia.State(bid, first).Phase == LivePhase.Idle);
        Assert.Equal(LivePhase.Active, a.LiveMedia.State(bid, second).Phase);
        await a.LiveMedia.StopAsync(bid, second).WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, second).Phase == LivePhase.Idle &&
            ad.Voice.Disposed && bd.Voice.Disposed && ad.Screen.Disposed);
        Assert.Empty(a.History.GetForPeer(bid));
        Assert.Empty(b.History.GetForPeer(aid));
        await a.SendTextAsync(bid, "chat still works");
        await Until(() => b.History.GetForPeer(aid).Count == 1);
    }

    [Fact]
    public async Task LosingTheMicrophoneEndsOnlyVoiceAndLeavesScreenAndChatUsable()
    {
        var host = new Devices();
        var guest = new Devices();
        await using var a = Profile("host", host);
        await using var b = Profile("guest", guest);
        var (aid, bid) = await Connect(a, b);
        a.LiveMedia.ConfirmAsync = b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(true);
        int frames = 0;
        b.LiveMedia.ScreenFrame += (_, _, _) => Interlocked.Increment(ref frames);
        await a.LiveMedia.StartAsync(bid, LiveKind.Screen).WaitAsync(Ct);
        await Until(() => Volatile.Read(ref frames) > 0);
        await b.LiveMedia.StartAsync(aid, LiveKind.Voice).WaitAsync(Ct);
        await Until(() => host.Voice?.Failed != null && guest.Voice?.Failed != null);

        var localError = Gate<string>();
        var remoteError = Gate<string>();
        a.LiveMedia.Notice += (_, text) => localError.TrySetResult(text);
        b.LiveMedia.Notice += (_, text) => remoteError.TrySetResult(text);
        host.Voice!.Failed!("Private endpoint name: microphone unplugged");
        Assert.Contains("Private endpoint name", await localError.Task.WaitAsync(Ct));
        var notice = await remoteError.Task.WaitAsync(Ct);
        Assert.Contains("other person's audio", notice);
        Assert.DoesNotContain("Private endpoint name", notice);
        await Until(() => a.LiveMedia.State(bid, LiveKind.Voice).Phase == LivePhase.Idle &&
            b.LiveMedia.State(aid, LiveKind.Voice).Phase == LivePhase.Idle &&
            host.Voice.Disposed && guest.Voice!.Disposed);
        var before = Volatile.Read(ref frames);
        await Until(() => Volatile.Read(ref frames) > before);
        await b.SendTextAsync(aid, "I can still see the screen");
        await Until(() => a.History.GetForPeer(bid).Count == 1);
        Assert.False(host.Screen!.Disposed);
    }

    [Fact]
    public async Task DeclineCancelAndDisconnectNeverStartCaptureFromALateAnswer()
    {
        var ad = new Devices();
        var bd = new Devices();
        await using var a = Profile("alice", ad);
        await using var b = Profile("bob", bd);
        var (aid, bid) = await Connect(a, b);
        b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(false);
        await a.LiveMedia.StartAsync(bid, LiveKind.Screen).WaitAsync(Ct);
        await Until(() => a.LiveMedia.State(bid, LiveKind.Screen).Phase == LivePhase.Idle);
        Assert.Null(ad.Screen);

        var shown = Gate<bool>();
        var withdrawn = Gate<bool>();
        var late = Gate<bool>();
        b.LiveMedia.ConfirmAsync = (_, ct) =>
        {
            ct.Register(() => withdrawn.TrySetResult(true));
            shown.TrySetResult(true);
            return late.Task;
        };
        var offer = a.LiveMedia.StartAsync(bid, LiveKind.Voice);
        await shown.Task.WaitAsync(Ct);
        await a.LiveMedia.StopAsync(bid, LiveKind.Voice).WaitAsync(Ct);
        await withdrawn.Task.WaitAsync(Ct);
        late.SetResult(true);
        await offer.WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Voice).Phase == LivePhase.Idle);
        Assert.Null(ad.Voice);
        Assert.Null(bd.Voice);

        a.LiveMedia.ConfirmAsync = b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(true);
        await a.LiveMedia.StartAsync(bid, LiveKind.Screen).WaitAsync(Ct);
        await Until(() => ad.Screen is not null && b.LiveMedia.State(aid, LiveKind.Screen).Phase == LivePhase.Active);
        await b.LiveMedia.RequestControlAsync(aid).WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Screen).Control == ControlPhase.Granted);
        var oldSession = b.LiveMedia.State(aid, LiveKind.Screen).SessionId;
        var oldSocket = a.Connections.GetConnection(bid)!;
        await oldSocket.DisposeAsync();
        await Until(() => ad.Screen!.Disposed && b.LiveMedia.State(aid, LiveKind.Screen).Phase == LivePhase.Idle);
        await Until(() => a.Connections.GetConnection(bid) is { } current && current != oldSocket &&
            a.LiveMedia.Available(bid) && b.LiveMedia.Available(aid));
        Assert.Equal(LivePhase.Idle, a.LiveMedia.State(bid, LiveKind.Screen).Phase);
        Assert.Equal(ControlPhase.Off, b.LiveMedia.State(aid, LiveKind.Screen).Control);
        Assert.False(b.LiveMedia.TrySendInput(aid, oldSession, new(RemoteInputKind.Move)));
        await a.SendTextAsync(bid, "reconnected without resuming sharing");
        await Until(() => b.History.GetForPeer(aid).Count == 1);
    }

    [Fact]
    public async Task OldViewerAndActivityCommandsCannotChangeTheNextShareWithTheSamePeer()
    {
        await using var a = Profile("host", new Devices());
        await using var b = Profile("viewer", new Devices());
        var (aid, bid) = await Connect(a, b);
        a.LiveMedia.ConfirmAsync = b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(true);
        const LiveKind screen = LiveKind.Screen;
        var host = new SimpleChat.ViewModels.LiveMediaActions(a.LiveMedia);
        var viewer = new SimpleChat.ViewModels.LiveMediaActions(b.LiveMedia);
        async Task<Guid> StartShare()
        {
            await host.StartAsync(bid, screen).WaitAsync(Ct);
            await Until(() => host.State(bid, screen).Phase == LivePhase.Active &&
                viewer.State(aid, screen).Phase == LivePhase.Active);
            return viewer.State(aid, screen).SessionId;
        }

        var old = await StartShare();
        await viewer.StopAsync(aid, screen, old).WaitAsync(Ct);
        await Until(() => host.State(bid, screen).Phase == LivePhase.Idle);
        var current = await StartShare();
        Assert.NotEqual(old, current);
        await viewer.RequestControlAsync(aid, old).WaitAsync(Ct);
        Assert.Equal(ControlPhase.Off, viewer.State(aid, screen).Control);
        await viewer.RequestControlAsync(aid, current).WaitAsync(Ct);
        await Until(() => viewer.State(aid, screen).Control == ControlPhase.Granted);

        await host.ReleaseControlAsync(bid, old).WaitAsync(Ct);
        await viewer.ReleaseControlAsync(aid, old).WaitAsync(Ct);
        await viewer.StopAsync(aid, screen, old).WaitAsync(Ct);
        await host.StopAsync(bid, screen, old).WaitAsync(Ct);
        Assert.Equal(new(current, LivePhase.Active, true, ControlPhase.Granted), host.State(bid, screen));
        Assert.Equal(new(current, LivePhase.Active, false, ControlPhase.Granted), viewer.State(aid, screen));
        await host.ReleaseControlAsync(bid, current).WaitAsync(Ct);
        await Until(() => viewer.State(aid, screen).Control == ControlPhase.Off);
        await host.StopAsync(bid, screen, current).WaitAsync(Ct);
        await Until(() => viewer.State(aid, screen).Phase == LivePhase.Idle);
    }

    [Fact]
    public async Task RegrantDoesNotRevivePacketsFromAnOldControlGrant()
    {
        var host = new Devices();
        await using var a = Profile("host", host);
        await using var b = Profile("viewer", new Devices());
        var (aid, bid) = await Connect(a, b);
        a.LiveMedia.ConfirmAsync = b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(true);
        var grants = new ConcurrentQueue<Guid>();
        b.Connections.MessageReceived += (_, e) =>
        {
            if (e.Message is LiveSignalMessage { Signal: LiveSignal.ControlGrant } grant)
                grants.Enqueue(grant.ControlId);
        };
        await a.LiveMedia.StartAsync(bid, LiveKind.Screen).WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Screen).Phase == LivePhase.Active && host.Screen != null);
        var sid = b.LiveMedia.State(aid, LiveKind.Screen).SessionId;
        var viewer = b.Connections.GetConnection(aid)!;
        Task Send(Guid session, Guid grant, RemoteInput input) => viewer.SendImmediateAsync(new RemoteInputMessage
            { SessionId = session, ControlId = grant, Input = input }, Ct);
        var wrong = new RemoteInput(RemoteInputKind.LeftDown, .1, .2);
        await Send(sid, Guid.NewGuid(), wrong); // accepted share, but no control permission
        await b.LiveMedia.RequestControlAsync(aid).WaitAsync(Ct);
        await Until(() => grants.Count == 1);
        var old = grants.First();
        await a.LiveMedia.ReleaseControlAsync(bid).WaitAsync(Ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Screen).Control == ControlPhase.Off);
        await b.LiveMedia.RequestControlAsync(aid).WaitAsync(Ct);
        await Until(() => grants.Count == 2);
        var current = grants.Last();
        Assert.NotEqual(old, current);
        await Send(sid, old, wrong);
        await Send(Guid.NewGuid(), current, wrong);
        var right = new RemoteInput(RemoteInputKind.RightDown, .5, .5);
        await Send(sid, current, right);
        await Until(() => host.Screen!.Inputs.Contains(right));
        Assert.DoesNotContain(wrong, host.Screen!.Inputs);
        await a.LiveMedia.StopAsync(bid, LiveKind.Screen).WaitAsync(Ct);
    }

    [Fact]
    public async Task PeersWithoutLiveMediaCanStillExchangeText()
    {
        await using var a = Profile("alice", new Devices());
        await using var b = Profile("other-os", new Devices { IsSupported = false });
        var (aid, bid) = await Connect(a, b);
        Assert.False(a.LiveMedia.Available(bid));
        Assert.False(b.LiveMedia.Available(aid));
        await a.SendTextAsync(bid, "hello");
        await Until(() => b.History.GetForPeer(aid).Count == 1);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var dial = a.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, Ct);
        const string peer = "text-only";
        using var textOnly = await listener.AcceptTcpClientAsync(Ct);
        var net = textOnly.GetStream();
        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(net, null, Ct));
        Assert.Equal(1, hello.LiveMediaVersion);
        var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
        await MessageFramer.WriteFrameAsync(net, new AuthAcceptMessage
            { PeerId = peer, DisplayName = peer, AppVersion = AppRelease.Version }, cipher, Ct);
        var socket = await dial;
        Assert.True(await socket.Authentication.WaitAsync(Ct));
        Assert.False(a.LiveMedia.Available(peer));
        await Assert.ThrowsAsync<InvalidOperationException>(() => socket.SendImmediateAsync(new LiveSignalMessage
            { Kind = LiveKind.Voice, SessionId = Guid.NewGuid(), Signal = LiveSignal.Offer }, Ct));
        await a.SendTextAsync(peer, "still compatible");
        Assert.Equal("still compatible", Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(net, cipher, Ct)).Text);
    }

    private ChatAppService Profile(string name, Devices devices) =>
        new(Path.Combine(_root.FullName, name, "chat.db"), false, false, devices);

    private async Task<(string, string)> Connect(ChatAppService a, ChatAppService b)
    {
        b.IncomingConnection += (_, r) => r.Decision.TrySetResult(true);
        await Task.WhenAll(a.StartAsync(Ct), b.StartAsync(Ct));
        var connection = await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, Ct);
        Assert.True(await connection.Authentication.WaitAsync(Ct));
        await Until(() => b.Connections.GetConnection(a.Identity.PeerId) is not null);
        return (a.Identity.PeerId, b.Identity.PeerId);
    }

    private async Task Until(Func<bool> done)
    {
        while (!done()) await Task.Delay(10, Ct);
    }

    private static TaskCompletionSource<T> Gate<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Devices : ILiveMediaDevices
    {
        public bool IsSupported { get; init; } = true;
        internal volatile ScreenDevice? Screen;
        internal volatile VoiceDevice? Voice;
        public ILiveScreenDevice CreateScreen() => Screen = new();
        public ILiveVoiceDevice CreateVoice() => Voice = new();
    }

    private sealed class VoiceDevice : ILiveVoiceDevice
    {
        internal volatile Action<byte[]>? Capture;
        internal volatile Action<string>? Failed;
        internal readonly ConcurrentQueue<byte[]> Heard = new();
        internal volatile bool Disposed;
        public void Start(Action<byte[]> captured, Action<string> failed) => (Capture, Failed) = (captured, failed);
        public void Play(byte[] pcm) => Heard.Enqueue(pcm);
        public void Dispose() => Disposed = true;
    }

    private sealed class ScreenDevice : ILiveScreenDevice
    {
        internal readonly byte[] Jpeg;
        internal readonly ConcurrentQueue<RemoteInput> Inputs = new();
        internal int Resets;
        internal volatile bool Disposed;
        public ScreenDevice()
        {
            using var bitmap = new SKBitmap(32, 24);
            bitmap.Erase(SKColors.CornflowerBlue);
            using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 75);
            Jpeg = data.ToArray();
        }
        public byte[] CaptureJpeg() => Jpeg;
        public void Apply(RemoteInput input) => Inputs.Enqueue(input);
        public void ResetInput() => Interlocked.Increment(ref Resets);
        public void Dispose() => Disposed = true;
    }

    public void Dispose()
    {
        foreach (var file in _root.GetFiles("chat.db", SearchOption.AllDirectories))
        {
            using var pool = new SqliteConnection($"Data Source={file.FullName}");
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(true);
        _deadline.Dispose();
    }
}
