using System.Collections.Concurrent;
using NAudio.Wave;
using SimpleChat.Services;

namespace SimpleChat.Tests;

public class WindowsVoiceDeviceTests
{
    private const int FrameSize = 640;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void CaptureReassemblesFragmentsAndDoesNotRetainDriverBuffers()
    {
        var frames = new List<byte[]>();
        var framer = new VoiceCaptureFramer(frames.Add);
        var original = Enumerable.Range(0, FrameSize * 4 + 19).Select(i => (byte)i).ToArray();
        int offset = 0;
        foreach (var length in new[] { 0, 1, 202, 436, 1, 2 * FrameSize + 17, FrameSize + 2 })
        {
            var driverBuffer = original.AsSpan(offset, length).ToArray();
            framer.Append(driverBuffer);
            driverBuffer.AsSpan().Fill(0xee);
            offset += length;
        }
        Assert.Equal(original.Length, offset);
        Assert.Equal(4, frames.Count);
        for (int i = 0; i < frames.Count; i++)
            Assert.Equal(original.AsSpan(i * FrameSize, FrameSize).ToArray(), frames[i]);
    }

    [Fact]
    public void PlaybackCopiesPcmAndSuppliesSilenceOnUnderrun()
    {
        var playback = new VoicePlaybackBuffer();
        Assert.Equal(WaveFormatEncoding.Pcm, playback.WaveFormat.Encoding);
        Assert.Equal(16_000, playback.WaveFormat.SampleRate);
        Assert.Equal(16, playback.WaveFormat.BitsPerSample);
        Assert.Equal(1, playback.WaveFormat.Channels);
        var pcm = Enumerable.Range(0, FrameSize).Select(i => (byte)i).ToArray();
        var original = (byte[])pcm.Clone();
        playback.Enqueue(pcm);
        pcm.AsSpan().Clear();
        var first = new byte[222];
        var rest = FilledFrame(0xff);
        Assert.Equal(first.Length, playback.Read(first));
        Assert.Equal(original[..first.Length], first);
        Assert.Equal(rest.Length, playback.Read(rest));
        Assert.Equal(original[first.Length..], rest[..(FrameSize - first.Length)]);
        Assert.Equal(new byte[first.Length], rest[(FrameSize - first.Length)..]);
    }

    [Fact]
    public void PlaybackDropsStaleSamplesEvenAfterPartialRead()
    {
        var stream = new FakeStream();
        using var device = new WindowsVoiceDevice(() => stream);
        device.Start(_ => { }, Assert.Fail);
        device.Play(FilledFrame(20));
        stream.Playback.Read(new byte[188]);
        var capacity = VoicePlaybackBuffer.CapacityBytes / FrameSize;
        for (int i = 1; i <= 30; i++) device.Play(FilledFrame((byte)i));
        device.Play(new byte[FrameSize - 1]); // Malformed packets must not disturb sample alignment.
        device.Play(new byte[FrameSize + 1]);
        for (int i = 30 - capacity + 1; i <= 30; i++)
            Assert.Equal(FilledFrame((byte)i), ReadFrame(stream));
        Assert.Equal(new byte[FrameSize], ReadFrame(stream));

        device.Play(FilledFrame(123));
        device.Dispose();
        device.Play(FilledFrame(44));
        Assert.Equal(new byte[FrameSize], ReadFrame(stream));
    }

    [Fact]
    public async Task SlowCaptureConsumerGetsOnlyTheNewestWaitingFrames()
    {
        using var release = new ManualResetEventSlim();
        var first = NewSignal();
        var done = NewSignal();
        var received = new ConcurrentQueue<byte>();
        var stream = new FakeStream();
        using var device = new WindowsVoiceDevice(() => stream);
        device.Start(frame =>
        {
            received.Enqueue(frame[0]);
            if (frame[0] == 0)
            {
                first.SetResult();
                if (!release.Wait(Timeout)) throw new TimeoutException();
            }
            if (frame[0] == 20) done.SetResult();
        }, message => done.TrySetException(new Exception(message)));
        stream.Capture(FilledFrame(0));
        await first.Task.WaitAsync(Timeout);
        try { for (byte i = 1; i <= 20; i++) stream.Capture(FilledFrame(i)); }
        finally { release.Set(); }
        await done.Task.WaitAsync(Timeout);
        Assert.Equal(new byte[] { 0, 17, 18, 19, 20 }, received.ToArray());
    }

    [Fact]
    public async Task EitherEndpointFailureClosesBothBeforeNotifyingExactlyOnce()
    {
        var stream = new FakeStream();
        using var device = new WindowsVoiceDevice(() => stream);
        var notified = NewSignal();
        int failureCount = 0, disposalsAtFailure = 0;
        device.Start(_ => { }, _ =>
        {
            Interlocked.Increment(ref failureCount);
            disposalsAtFailure = stream.Disposals;
            device.Dispose(); // The consumer may tear down immediately from its callback.
            notified.TrySetResult();
        });
        await Task.WhenAll(Task.Run(() => stream.Stopped("microphone removed")),
            Task.Run(() => stream.Stopped("speaker removed")));
        await notified.Task.WaitAsync(Timeout);
        Assert.Equal(1, stream.Disposals);
        Assert.Equal(1, disposalsAtFailure);
        Assert.Equal(1, failureCount);
        Assert.Throws<ObjectDisposedException>(() => device.Start(_ => { }, _ => { }));
    }

    [Fact]
    public async Task CaptureConsumerCanDisposeWithoutDeliveringQueuedSpeech()
    {
        var stream = new FakeStream();
        using var device = new WindowsVoiceDevice(() => stream);
        var done = NewSignal();
        var callbacks = 0;
        device.Start(_ =>
        {
            Interlocked.Increment(ref callbacks);
            device.Dispose();
            done.TrySetResult();
        }, message => done.TrySetException(new Exception(message)));
        Assert.Throws<InvalidOperationException>(() => device.Start(_ => { }, _ => { }));
        stream.Capture(new byte[FrameSize * 2]);
        await done.Task.WaitAsync(Timeout);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public void PartialStartupFailureClosesResourcesAndDoesNotStartDelivery()
    {
        var stream = new FakeStream { Starting = () => throw new IOException("access denied") };
        using var device = new WindowsVoiceDevice(() => stream);
        var failures = new List<string>();
        device.Start(_ => Assert.Fail("capture after failed startup"), failures.Add);
        Assert.Contains("access denied", Assert.Single(failures));
        Assert.Equal(1, stream.Disposals);
        stream.Capture(FilledFrame(1));
        stream.Stopped("late");
        device.Dispose();
        Assert.Single(failures);
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public async Task DisposeSerializesWithStartupAndIgnoresLateNativeEvents()
    {
        using var release = new ManualResetEventSlim();
        var starting = NewSignal();
        var stopping = NewSignal();
        var stream = new FakeStream
        {
            Starting = () => { starting.SetResult(); if (!release.Wait(Timeout)) throw new TimeoutException(); }
        };
        using var device = new WindowsVoiceDevice(() => stream);
        int callbacks = 0;
        var start = Task.Run(() => device.Start(_ => Interlocked.Increment(ref callbacks),
            _ => Interlocked.Increment(ref callbacks)));
        await starting.Task.WaitAsync(Timeout);
        var stop = Task.Run(() => { stopping.SetResult(); device.Dispose(); });
        try { await stopping.Task.WaitAsync(Timeout); }
        finally { release.Set(); }
        await Task.WhenAll(start, stop).WaitAsync(Timeout);
        stream.Capture(FilledFrame(3));
        stream.Stopped("late");
        device.Dispose();
        Assert.Equal(1, stream.Disposals);
        Assert.Equal(0, callbacks);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static byte[] FilledFrame(byte value) => Enumerable.Repeat(value, FrameSize).ToArray();

    private static byte[] ReadFrame(FakeStream stream)
    {
        var frame = FilledFrame(0xff);
        Assert.Equal(frame.Length, stream.Playback.Read(frame));
        return frame;
    }

    // Nothing in these tests enumerates or opens the machine's audio devices.
    private sealed class FakeStream : IVoiceAudioStream
    {
        public Action? Starting { get; init; }
        public IWaveProvider Playback { get; private set; } = null!;
        public Action<ReadOnlySpan<byte>> Capture { get; private set; } = null!;
        public Action<string> Stopped { get; private set; } = null!;
        public int Disposals;

        public void Start(IWaveProvider playback, Action<ReadOnlySpan<byte>> capture, Action<string> stopped)
        {
            (Playback, Capture, Stopped) = (playback, capture, stopped);
            Starting?.Invoke();
        }

        public void Dispose()
        {
            Interlocked.Increment(ref Disposals);
            Stopped("intentional stop");
        }
    }
}
