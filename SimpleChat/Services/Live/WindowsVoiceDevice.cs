using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Utils;
using NAudio.Wave;
using SimpleChat.Models;

namespace SimpleChat.Services;

internal sealed class WindowsVoiceDevice(Func<IVoiceAudioStream> createStream) : ILiveVoiceDevice
{
    public WindowsVoiceDevice() : this(() => OperatingSystem.IsWindows()
        ? new WasapiVoiceStream() : throw new PlatformNotSupportedException("Voice calls require Windows.")) { }

    private readonly Lock _lifetime = new();
    private readonly VoicePlaybackBuffer _playback = new();
    // Neither the native capture thread nor the socket reader should have to wait for the other end.
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private IVoiceAudioStream? _stream;
    private Action<string>? _failed;
    private volatile bool _closed;

    public void Start(Action<byte[]> captured, Action<string> failed)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentNullException.ThrowIfNull(failed);
        string error;
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_failed != null) throw new InvalidOperationException("Voice capture already started.");
            _failed = failed;
            try
            {
                var framer = new VoiceCaptureFramer(frame => _outgoing.Writer.TryWrite(frame));
                _stream = createStream();
                _stream.Start(_playback, framer.Append, DeviceStopped);
                _ = Task.Run(() => DeliverFramesAsync(captured));
                return;
            }
            catch (Exception ex) { error = $"Could not open voice devices: {ex.Message}"; }
        }
        Close(error);
    }

    private async Task DeliverFramesAsync(Action<byte[]> captured)
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (_closed) return;
                captured(frame);
            }
        }
        catch (Exception ex) { Close($"Voice capture failed: {ex.Message}"); }
    }

    private void DeviceStopped(string error)
    {
        // WASAPI Dispose joins its own workers. Never run teardown inline on a native callback.
        if (!_closed) _ = Task.Run(() => Close(error));
    }

    public void Play(byte[] pcm)
    {
        if (LiveLimits.IsValidVoice(pcm)) _playback.Enqueue(pcm);
    }

    public void Dispose() => Close(null);

    private void Close(string? error)
    {
        Action<string>? failed;
        lock (_lifetime)
        {
            if (_closed) return;
            _closed = true;
            _outgoing.Writer.TryComplete();
            _playback.Close();
            try { _stream?.Dispose(); } // Native callbacks never take _lifetime.
            catch (Exception ex) { Trace.TraceWarning("Voice device shutdown: {0}", ex.Message); }
            _stream = null;
            while (_outgoing.Reader.TryRead(out _)) { }
            failed = _failed;
            _failed = null;
        }
        if (error != null) failed?.Invoke(error);
    }
}

// Capture spans belong to WASAPI and are valid only until the single capture worker returns.
internal sealed class VoiceCaptureFramer(Action<byte[]> emit)
{
    private byte[] _frame = new byte[LiveLimits.VoiceFrameBytes];
    private int _filled;

    public void Append(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var n = Math.Min(data.Length, _frame.Length - _filled);
            data[..n].CopyTo(_frame.AsSpan(_filled));
            data = data[n..];
            _filled += n;
            if (_filled != _frame.Length) continue;
            var completed = _frame;
            _frame = new byte[LiveLimits.VoiceFrameBytes];
            _filled = 0;
            emit(completed);
        }
    }
}

internal sealed class VoicePlaybackBuffer : IWaveProvider
{
    // At most 80 ms queued here, in addition to the Windows engine/device latency.
    internal const int CapacityBytes = 4 * LiveLimits.VoiceFrameBytes;
    private readonly Lock _gate = new();
    private CircularBuffer? _buffer = new(CapacityBytes);
    public WaveFormat WaveFormat { get; } = new(LiveLimits.VoiceSampleRate, 16, 1);

    public void Enqueue(ReadOnlySpan<byte> frame)
    {
        lock (_gate)
        {
            if (_buffer == null) return;
            var stale = _buffer.Count + frame.Length - CapacityBytes;
            if (stale > 0) _buffer.Advance(stale);
            _buffer.Write(frame);
        }
    }

    public int Read(Span<byte> destination)
    {
        lock (_gate)
        {
            int n = _buffer?.Read(destination) ?? 0;
            destination[n..].Clear(); // Network underrun is silence, never end-of-stream.
            return destination.Length;
        }
    }

    public void Close() { lock (_gate) _buffer = null; }
}

internal interface IVoiceAudioStream : IDisposable
{
    void Start(IWaveProvider playback, Action<ReadOnlySpan<byte>> capture, Action<string> stopped);
}

[SupportedOSPlatform("windows")]
internal sealed class WasapiVoiceStream : IVoiceAudioStream
{
    private readonly Stack<IDisposable> _resources = new();

    public void Start(IWaveProvider playback, Action<ReadOnlySpan<byte>> capture, Action<string> stopped)
    {
        using var devices = new MMDeviceEnumerator();
        var speakers = Own(devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications));
        var microphone = Own(devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications));
        var player = Own(new WasapiPlayerBuilder().WithDevice(speakers).WithSharedMode()
            .WithCategory(AudioStreamCategory.Communications).WithLatency(40).Build());
        var recorder = Own(new WasapiRecorderBuilder().WithDevice(microphone).WithSharedMode()
            .WithCommunicationsMode().WithFormat(playback.WaveFormat).WithBufferLength(20).Build());
        player.PlaybackStopped += (_, e) => stopped(e.Exception?.Message ?? "The speaker stopped.");
        recorder.RecordingStopped += (_, e) => stopped(e.Exception?.Message ?? "The microphone stopped.");
        recorder.DataAvailable += (data, _, _, _) => capture(data);
        player.Init(playback);
        player.Play();
        recorder.StartRecording();
    }

    private T Own<T>(T resource) where T : IDisposable
    {
        _resources.Push(resource);
        return resource;
    }

    public void Dispose()
    {
        // Also unwinds partial startup, e.g. the speaker opened but microphone access was denied.
        while (_resources.TryPop(out var resource))
        {
            try { resource.Dispose(); }
            catch (Exception ex) { Trace.TraceWarning("WASAPI resource shutdown: {0}", ex.Message); }
        }
    }
}
