using System.Buffers.Binary;
using System.Diagnostics;
using NAudio.Wave;
using SimpleChat.Models;

namespace SimpleChat.Services;

// Each operation opens exactly one endpoint. Dispose cancels/joins it; stopped reports
// an unexpected failure or natural end of playback. A call composes the same two opens.
internal interface IVoiceEndpointStreams
{
    VoiceEndpointList Enumerate();
    IDisposable OpenCapture(string? id, Action<ReadOnlySpan<byte>> capture, Action<Exception?> stopped, CancellationToken ct);
    IDisposable OpenPlayback(string? id, IWaveProvider playback, Action<Exception?> stopped, CancellationToken ct);
}

internal sealed class WindowsVoicePlatform : IVoicePlatform
{
    internal static readonly WaveFormat PcmFormat = new(LiveLimits.VoiceSampleRate, 16, 1);
    private readonly IVoiceEndpointStreams? _endpoints;
    private readonly TimeSpan _micDuration, _speakerTimeout;
    public WindowsVoicePlatform() : this(OperatingSystem.IsWindows() ? new WasapiEndpoints() : null,
        TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(4)) { }

    internal WindowsVoicePlatform(IVoiceEndpointStreams? endpoints, TimeSpan micDuration, TimeSpan speakerTimeout) =>
        (_endpoints, _micDuration, _speakerTimeout) = (endpoints, micDuration, speakerTimeout);

    public bool IsSupported => _endpoints is not null;
    private IVoiceEndpointStreams Endpoints => _endpoints ?? throw new PlatformNotSupportedException("Voice devices require Windows.");
    public VoiceEndpointList Enumerate() => Endpoints.Enumerate();

    public ILiveVoiceDevice CreateVoice(VoiceSelection selection)
    {
        var endpoints = Endpoints;
        return new WindowsVoiceDevice(() => new WasapiVoiceStream(endpoints, selection));
    }

    public Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(level);
        var meter = new MicrophoneMeter();
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool received = false;
        using (Endpoints.OpenCapture(inputId, meter.Append, ex => stopped.TrySetResult(ex), ct))
        {
            long start = Stopwatch.GetTimestamp();
            var interval = TimeSpan.FromMilliseconds(100);
            while (!stopped.Task.IsCompleted)
            {
                var remaining = _micDuration - Stopwatch.GetElapsedTime(start);
                if (remaining <= TimeSpan.Zero) break;
                await Task.WhenAny(stopped.Task, Task.Delay(remaining < interval ? remaining : interval, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (Stopwatch.GetElapsedTime(start) < _micDuration) ReportPeak();
            }
        }
        ct.ThrowIfCancellationRequested();
        if (stopped.Task.IsCompleted)
            throw await stopped.Task.ConfigureAwait(false) ?? new IOException("The microphone stopped. Reconnect it and try again.");
        ReportPeak(); // Include the last packet before capture was stopped and joined.
        if (!received)
            throw new IOException("The microphone delivered no audio frames. Reconnect it, check Windows microphone privacy settings for desktop apps, and try again.");

        void ReportPeak()
        {
            // Report away from the native callback; never retain samples or open a speaker.
            if (meter.TakePeak() is not { } peak) return;
            received = true;
            level.Report(peak);
        }
    }, ct);

    public Task TestSpeakersAsync(string? outputId, CancellationToken ct) => Task.Run(async () =>
    {
        var tone = new LocalSpeakerTone();
        var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var speakers = Endpoints.OpenPlayback(outputId, tone, ex => stopped.TrySetResult(ex), ct);
        Exception? error;
        try { error = await stopped.Task.WaitAsync(_speakerTimeout, ct).ConfigureAwait(false); }
        catch (TimeoutException ex) { throw new IOException("The speakers did not finish playing. Check the output device and retry.", ex); }
        ct.ThrowIfCancellationRequested();
        if (error is not null) throw error;
        if (!tone.Finished) throw new IOException("The speakers stopped before playing the test tone. Reconnect them and retry.");
    }, ct);
}

internal sealed class MicrophoneMeter
{
    private readonly Lock _gate = new();
    private int _peak = -1;
    public void Append(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length < sizeof(short)) return;
        int peak = 0;
        for (int i = 0; i + 1 < pcm.Length; i += sizeof(short))
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
        lock (_gate) _peak = Math.Max(_peak, peak);
    }

    public double? TakePeak()
    {
        lock (_gate)
        {
            int peak = _peak;
            _peak = -1;
            return peak < 0 ? null : peak / 32768.0;
        }
    }
}

internal sealed class LocalSpeakerTone : IWaveProvider
{
    public WaveFormat WaveFormat => WindowsVoicePlatform.PcmFormat;
    private const int Samples = LiveLimits.VoiceSampleRate; // One second, 440 Hz, with 15 ms fades.
    private const int Fade = Samples * 15 / 1000;
    private int _position;
    public bool Finished => _position == Samples;
    public int Read(Span<byte> destination)
    {
        int count = Math.Min(destination.Length / sizeof(short), Samples - _position);
        for (int i = 0; i < count; i++, _position++)
        {
            double envelope = Math.Min(Fade, Math.Min(_position, Samples - 1 - _position)) / (double)Fade;
            short sample = (short)(2500 * envelope * Math.Sin(Math.Tau * 440 * _position / Samples));
            BinaryPrimitives.WriteInt16LittleEndian(destination[(i * 2)..], sample);
        }
        return count * sizeof(short);
    }
}
