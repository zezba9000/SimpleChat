using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using NAudio.Wave;
using SimpleChat.Models;
using SimpleChat.Persistence;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public sealed class VoiceRoutingTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("SimpleChatVoice-");
    private string PathFor(string name) => Path.Combine(_root.FullName, name + ".db");
    private ChatAppService Open(string name, IVoicePlatform platform) => new(PathFor(name), false, false, null, platform);

    [Fact]
    public async Task ExistingProfileKeepsItsIdentityAndIndependentChoicesSurviveRestart()
    {
        var platform = new Platform();
        string peerId;
        using (var old = new AppDatabase(PathFor("legacy")))
        {
            peerId = new LocalIdentityStore(old).GetOrCreate().PeerId;
            using var cmd = old.Connection.CreateCommand();
            cmd.CommandText = "DROP TABLE voice_settings"; // DB as written before this feature
            cmd.ExecuteNonQuery();
        }
        await using (var profile = Open("legacy", platform))
        {
            Assert.Equal(peerId, profile.Identity.PeerId);
            Assert.Equal(new VoiceSelection(), profile.VoiceSettings.Selection);
            await profile.VoiceSettings.SaveAsync(new("mic's endpoint", "headphones"));
        }
        Task saveBeforeQuitting;
        await using (var profile = Open("legacy", platform))
        {
            Assert.Equal(new("mic's endpoint", "headphones"), profile.VoiceSettings.Selection);
            saveBeforeQuitting = profile.VoiceSettings.SaveAsync(new(OutputId: "headphones"));
        }
        Assert.True(saveBeforeQuitting.IsCompletedSuccessfully);
        await using (var profile = Open("legacy", platform))
            Assert.Equal(new(null, "headphones"), profile.VoiceSettings.Selection);
        Assert.Empty(platform.Opened);
        Assert.Equal(0, platform.Lists);
    }

    [Fact]
    public async Task RealCallUsesBothPeersSelectedDevicesAndNewSelectionsOnlyOnNextCall()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var alice = new Platform();
        var bob = new Platform();
        await using var a = Open("alice", alice);
        await using var b = Open("bob", bob);
        var selectedA = new VoiceSelection("array mic", "headset");
        var selectedB = new VoiceSelection(null, "usb speakers");
        await a.VoiceSettings.SaveAsync(selectedA);
        await b.VoiceSettings.SaveAsync(selectedB);
        var aid = a.Identity.PeerId;
        var bid = b.Identity.PeerId;
        b.IncomingConnection += (_, offer) => offer.Decision.TrySetResult(true);
        a.LiveMedia.ConfirmAsync = b.LiveMedia.ConfirmAsync = (_, _) => Task.FromResult(true);
        await Task.WhenAll(a.StartAsync(ct), b.StartAsync(ct));
        var socket = await a.Connections.ConnectAsync("127.0.0.1", b.Connections.LocalPort, ct);
        Assert.True(await socket.Authentication.WaitAsync(ct));
        async Task Until(Func<bool> ready)
        {
            while (!ready()) await Task.Delay(10, ct);
        }
        await Until(() => a.LiveMedia.Available(bid) && b.LiveMedia.Available(aid));
        Assert.Empty(alice.Opened);
        await a.LiveMedia.StartAsync(bid, LiveKind.Voice).WaitAsync(ct);
        await Until(() => alice.Opened.FirstOrDefault()?.Capture != null && bob.Opened.FirstOrDefault()?.Capture != null);
        var firstA = Assert.Single(alice.Opened);
        var firstB = Assert.Single(bob.Opened);
        Assert.Equal(selectedA, firstA.Selection);
        Assert.Equal(selectedB, firstB.Selection);
        var saving = a.VoiceSettings.SaveAsync(new VoiceSelection("usb mic", null));
        // Drive the real PCM framer, network path and playback buffer without opening a device.
        var pcm = Enumerable.Repeat((byte)73, LiveLimits.VoiceFrameBytes).ToArray();
        firstA.Capture!(pcm.AsSpan(0, 100));
        firstA.Capture!(pcm.AsSpan(100));
        var heard = new byte[pcm.Length];
        await Until(() => { firstB.Playback!.Read(heard); return heard[0] != 0; });
        Assert.Equal(pcm, heard);
        Assert.Same(firstA, Assert.Single(alice.Opened));

        await a.LiveMedia.StopAsync(bid, LiveKind.Voice).WaitAsync(ct);
        await Until(() => b.LiveMedia.State(aid, LiveKind.Voice).Phase == LivePhase.Idle && firstB.Disposed);
        await b.LiveMedia.StartAsync(aid, LiveKind.Voice).WaitAsync(ct);
        await Until(() => alice.Opened.Count == 2 && bob.Opened.Count == 2);
        Assert.True(saving.IsCompletedSuccessfully);
        Assert.Equal(new("usb mic", null), alice.Opened.Last().Selection);
        Assert.Equal(selectedB, bob.Opened.Last().Selection);
    }

    [Fact]
    public async Task DeviceChecksAreIndependentAndShutdownStopsAnActiveMicrophoneTest()
    {
        var platform = new Platform();
        var app = Open("local", platform);
        Task? running = null;
        try
        {
            var settings = app.VoiceSettings;
            Assert.Empty((await settings.EnumerateAsync(default)).Outputs);
            var error = await Assert.ThrowsAsync<IOException>(() => settings.TestSpeakersAsync("missing", default));
            Assert.Contains("missing", error.Message);
            running = settings.TestMicrophoneAsync("test mic", new Progress<double>(), default);
            Assert.Equal("test mic", await platform.TestInput.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(platform.Opened);
        }
        finally { await app.DisposeAsync(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running!);
        Assert.Empty(platform.Opened);
    }

    private sealed class Platform : IVoicePlatform
    {
        public readonly ConcurrentQueue<Audio> Opened = new();
        public readonly TaskCompletionSource<string?> TestInput = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Lists;
        public bool IsSupported => true;
        public VoiceEndpointList Enumerate()
        {
            Interlocked.Increment(ref Lists);
            return new([new("test mic", "Mic")], [], "test mic", null);
        }
        public ILiveVoiceDevice CreateVoice(VoiceSelection selection) => new WindowsVoiceDevice(() =>
        {
            var audio = new Audio(selection);
            Opened.Enqueue(audio);
            return audio;
        });
        public Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct)
        {
            TestInput.TrySetResult(inputId);
            return Task.Delay(Timeout.Infinite, ct);
        }
        public Task TestSpeakersAsync(string? outputId, CancellationToken ct) => throw new IOException($"Unavailable: {outputId}");
    }

    private sealed class Audio(VoiceSelection selection) : IVoiceAudioStream
    {
        public VoiceSelection Selection => selection;
        public volatile Action<ReadOnlySpan<byte>>? Capture;
        public IWaveProvider? Playback;
        public volatile bool Disposed;
        public void Start(IWaveProvider playback, Action<ReadOnlySpan<byte>> capture, Action<string> stopped)
        {
            Playback = playback;
            Capture = capture;
        }
        public void Dispose() => Disposed = true;
    }

    public void Dispose()
    {
        foreach (var file in _root.GetFiles("*.db"))
        {
            using var pool = new SqliteConnection($"Data Source={file.FullName}");
            SqliteConnection.ClearPool(pool);
        }
        _root.Delete(true);
    }
}
