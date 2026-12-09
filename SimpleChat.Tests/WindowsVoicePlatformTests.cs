using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.Wave;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public class WindowsVoicePlatformTests
{
    [Fact]
    public void ConstructionDoesNotRequireAudioHardware()
    {
        Assert.Equal(OperatingSystem.IsWindows(), new WindowsVoicePlatform().IsSupported);
        var unavailable = new WindowsVoicePlatform(null, TimeSpan.Zero, TimeSpan.Zero);
        Assert.False(unavailable.IsSupported);
        Assert.Throws<PlatformNotSupportedException>(() => unavailable.Enumerate());
        Assert.Throws<PlatformNotSupportedException>(() => unavailable.CreateVoice(new()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SilentPacketsAreDifferentFromNoPackets(bool sendSilence)
    {
        var fake = new Endpoints { Samples = sendSilence ? [0, 0] : [] };
        var levels = new Levels();
        Task test = Platform(fake).TestMicrophoneAsync("USB microphone", levels, default);
        if (sendSilence)
        {
            await test;
            Assert.Equal(0, Assert.Single(levels.Values));
        }
        else
        {
            var ex = await Assert.ThrowsAsync<IOException>(() => test);
            Assert.Contains("no audio frames", ex.Message);
            Assert.Empty(levels.Values);
        }
        Assert.Equal("USB microphone", Assert.Single(fake.Inputs));
        Assert.Empty(fake.Outputs);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public async Task MicrophoneCoalescesPacketsAndHandlesNegativeFullScale()
    {
        var fake = new Endpoints { Samples = [0xff, 0x7f, 0, 0x80], Repeat = 1000 };
        var levels = new Levels();
        await Platform(fake).TestMicrophoneAsync(null, levels, default);
        Assert.Null(Assert.Single(fake.Inputs));
        Assert.Equal(1, Assert.Single(levels.Values));
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public async Task SpeakerTestProducesOneSecondOfQuietPcmOnlyOnSelectedOutput()
    {
        var fake = new Endpoints { ReadTone = true };
        await Platform(fake).TestSpeakersAsync("headphones", default);
        Assert.Empty(fake.Inputs);
        Assert.Equal("headphones", Assert.Single(fake.Outputs));
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(16000, fake.Played.Count);
        Assert.Equal(0, fake.Played[0]);
        Assert.Equal(0, fake.Played[^1]);
        Assert.InRange(fake.Played.Max(), (short)2000, (short)2500);
        Assert.InRange(fake.Played.Min(), (short)-2500, (short)-2000);
        int crossings = Enumerable.Range(1, fake.Played.Count - 1)
            .Count(i => fake.Played[i] > 0 && fake.Played[i - 1] <= 0);
        Assert.InRange(crossings, 439, 441);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationDisposesBeforeReturning(bool input)
    {
        var fake = new Endpoints();
        var platform = new WindowsVoicePlatform(fake, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        using var cts = new CancellationTokenSource();
        var test = input ? platform.TestMicrophoneAsync(null, new Levels(), cts.Token)
            : platform.TestSpeakersAsync(null, cts.Token);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, fake.Disposed);
        Assert.Equal(input ? 1 : 0, fake.Inputs.Count);
        Assert.Equal(input ? 0 : 1, fake.Outputs.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerFaultIsNotMistakenForTestCompletion(bool input)
    {
        var fake = new Endpoints { Fault = new IOException("USB audio disconnected") };
        var platform = Platform(fake);
        var error = await Assert.ThrowsAsync<IOException>(() => input
            ? platform.TestMicrophoneAsync(null, new Levels(), default) : platform.TestSpeakersAsync(null, default));
        Assert.Same(fake.Fault, error);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public async Task NonAdvancingSpeakerHasAnActionableDeadline()
    {
        var fake = new Endpoints();
        var ex = await Assert.ThrowsAsync<IOException>(() => Platform(fake).TestSpeakersAsync(null, default));
        Assert.Contains("did not finish", ex.Message);
        Assert.Equal(1, fake.Disposed);
    }

    [Fact]
    public async Task AlreadyCancelledTestsNeverOpenDevices()
    {
        var fake = new Endpoints();
        var platform = Platform(fake);
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => platform.TestSpeakersAsync(null, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => platform.TestMicrophoneAsync(null, new Levels(), cancelled));
        Assert.Empty(fake.Inputs);
        Assert.Empty(fake.Outputs);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("usb microphone", "headphones")]
    public void CallOpensBothSelectedEndpoints(string? input, string? output)
    {
        var fake = new Endpoints();
        using (var call = Platform(fake).CreateVoice(new(input, output)))
        {
            call.Start(_ => { }, Assert.Fail);
            Assert.Equal(input, Assert.Single(fake.Inputs));
            Assert.Equal(output, Assert.Single(fake.Outputs));
        }
        Assert.Equal(2, fake.Disposed);
    }

    [Fact]
    public void MissingSelectedMicrophoneDoesNotStartDefaultAndReleasesSpeaker()
    {
        var fake = new Endpoints { MissingInput = true };
        using var call = Platform(fake).CreateVoice(new("unplugged", "speaker"));
        string? failure = null;
        call.Start(_ => Assert.Fail("Unexpected capture"), error => failure = error);
        Assert.Contains("unplugged", failure);
        Assert.Equal("unplugged", Assert.Single(fake.Inputs));
        Assert.Equal("speaker", Assert.Single(fake.Outputs));
        Assert.Equal(1, fake.Disposed);
    }

    [Theory]
    [InlineData(0x80070005u, true, "desktop apps")]
    [InlineData(0x80070005u, false, "output")]
    [InlineData(0x8889000Au, true, "exclusively")]
    [InlineData(0x80070490u, false, "Reconnect")]
    [InlineData(0x88890008u, true, "format")]
    public void ErrorsIdentifyStageAndRemedy(uint code, bool input, string advice)
    {
        var ex = WindowsAudioError.Describe("Start USB headset", new COMException("Driver failure", (int)code), input);
        Assert.StartsWith("Start USB headset:", ex.Message);
        Assert.Contains(advice, ex.Message);
        Assert.Contains($"0x{code:X8}", ex.Message);
    }

    private static WindowsVoicePlatform Platform(Endpoints endpoints) =>
        new(endpoints, TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(80));

    private sealed class Levels : IProgress<double>
    {
        public readonly List<double> Values = [];
        public void Report(double value) => Values.Add(value);
    }

    private sealed class Endpoints : IVoiceEndpointStreams
    {
        public readonly List<string?> Inputs = [], Outputs = [];
        public readonly List<short> Played = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Samples = [];
        public int Repeat = 1, Disposed;
        public bool ReadTone, MissingInput;
        public IOException? Fault;

        public VoiceEndpointList Enumerate() => throw new InvalidOperationException("Tests and calls must open only their requested endpoints.");
        public IDisposable OpenCapture(string? id, Action<ReadOnlySpan<byte>> capture, Action<Exception?> stopped, CancellationToken ct)
        {
            Inputs.Add(id);
            if (MissingInput) throw new IOException($"Unavailable: {id}");
            for (int i = 0; i < Repeat; i++) capture(Samples);
            if (Fault != null) stopped(Fault);
            Started.TrySetResult();
            return new Handle(this);
        }

        public IDisposable OpenPlayback(string? id, IWaveProvider playback, Action<Exception?> stopped, CancellationToken ct)
        {
            Outputs.Add(id);
            if (Fault != null) stopped(Fault);
            else if (ReadTone)
            {
                var scratch = new byte[222];
                int n;
                while ((n = playback.Read(scratch)) > 0)
                    for (int i = 0; i < n; i += 2) Played.Add(BinaryPrimitives.ReadInt16LittleEndian(scratch.AsSpan(i)));
                stopped(null);
            }
            Started.TrySetResult();
            return new Handle(this);
        }

        private sealed class Handle(Endpoints owner) : IDisposable
        {
            public void Dispose() => Interlocked.Increment(ref owner.Disposed);
        }
    }
}
