using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SimpleChat.Services;

[SupportedOSPlatform("windows")]
internal sealed class WasapiEndpoints : IVoiceEndpointStreams
{
    public VoiceEndpointList Enumerate()
    {
        using var devices = CreateEnumerator();
        var (inputs, defaultInput) = List(devices, DataFlow.Capture);
        var (outputs, defaultOutput) = List(devices, DataFlow.Render);
        return new(inputs, outputs, defaultInput, defaultOutput);
    }

    private static MMDeviceEnumerator CreateEnumerator()
    {
        try { return new MMDeviceEnumerator(); }
        catch (Exception ex) { throw WindowsAudioError.Describe("Access Windows audio devices", ex, false); }
    }

    private static (List<VoiceEndpoint>, string?) List(MMDeviceEnumerator devices, DataFlow flow)
    {
        try
        {
            var endpoints = new List<VoiceEndpoint>();
            using var collection = devices.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var endpoint in collection)
                using (endpoint) endpoints.Add(new(endpoint.ID, endpoint.FriendlyName));
            if (!devices.TryGetDefaultAudioEndpoint(flow, Role.Communications, out var current)) return (endpoints, null);
            using (current) return (endpoints, current.ID);
        }
        catch (Exception ex)
        {
            throw WindowsAudioError.Describe($"List Windows {(flow == DataFlow.Capture ? "microphones" : "speakers")}", ex, flow == DataFlow.Capture);
        }
    }

    public IDisposable OpenCapture(string? id, Action<ReadOnlySpan<byte>> capture, Action<Exception?> stopped, CancellationToken ct) =>
        Open(id, capture, null, stopped, ct);

    public IDisposable OpenPlayback(string? id, IWaveProvider playback, Action<Exception?> stopped, CancellationToken ct) =>
        Open(id, null, playback, stopped, ct);

    private static IDisposable Open(string? id, Action<ReadOnlySpan<byte>>? capture, IWaveProvider? playback,
        Action<Exception?> stopped, CancellationToken ct)
    {
        // GetService, use and release the capture/render client on one MTA thread. Never run
        // disposal on a native callback or leave it running after returning from a cancelled test.
        ct.ThrowIfCancellationRequested();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                Stream(id, capture, playback, started, lifetime.Token);
                if (!lifetime.IsCancellationRequested) stopped(null); // A finite source drained.
            }
            catch (Exception ex)
            {
                // Publish startup failure only after all partially opened COM objects were released.
                if (!started.TrySetException(ex) && !lifetime.IsCancellationRequested) stopped(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var owner = new StreamOwner(lifetime, worker);
        try { started.Task.GetAwaiter().GetResult(); return owner; }
        catch { owner.Dispose(); throw; }
    }

    private sealed class StreamOwner(CancellationTokenSource lifetime, Task worker) : IDisposable
    {
        public void Dispose()
        {
            lifetime.Cancel();
            try { worker.GetAwaiter().GetResult(); }
            finally { lifetime.Dispose(); }
        }
    }

    private static void Stream(string? id, Action<ReadOnlySpan<byte>>? capture, IWaveProvider? playback,
        TaskCompletionSource started, CancellationToken ct)
    {
        bool input = capture != null;
        var flow = input ? DataFlow.Capture : DataFlow.Render;
        string target = $"{(id is null ? "default communications" : "selected")} {(input ? "microphone" : "speakers")}";
        string stage = "Find";
        try
        {
            ct.ThrowIfCancellationRequested();
            using var devices = new MMDeviceEnumerator();
            using var endpoint = Resolve(devices, id, flow);
            target += $" ({endpoint.FriendlyName})";
            stage = "Open";
            using var signal = new AutoResetEvent(false);
            using var client = endpoint.CreateAudioClient();
            stage = "Configure";
            if (client.SupportsAudioClient2) client.SetClientProperties(AudioStreamCategory.Communications);
            // Both the wire and the meter use PCM16 mono. WASAPI handles mix-rate/channel
            // conversion; probing IsFormatSupported without the conversion flags would reject
            // e.g. perfectly usable 48 kHz stereo devices. Shared event-driven mode requires
            // both duration arguments to be zero (NAudio 3.3's builders pass nonzero latency).
            var format = WindowsVoicePlatform.PcmFormat;
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm |
                AudioClientStreamFlags.SrcDefaultQuality | AudioClientStreamFlags.EventCallback,
                0, 0, format, Guid.Empty);
            client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
            int capacity = client.BufferSize, align = format.BlockAlign;
            var reader = input ? client.AudioCaptureClient : null;
            var writer = input ? null : client.AudioRenderClient;
            byte[] silence = input ? new byte[capacity * align] : [];
            WaitHandle[] handles = [ct.WaitHandle, signal];
            stage = "Start";
            ct.ThrowIfCancellationRequested();
            bool eof = writer != null && Fill(writer, playback!, capacity, align);
            client.Start();
            bool cleanExit = false;
            try
            {
                started.SetResult();
                stage = input ? "Read from" : "Play through";
                while (WaitHandle.WaitAny(handles, 250) != 0 && !ct.IsCancellationRequested)
                {
                    if (reader != null)
                    {
                        // NAudio 3.3's WasapiRecorder.ReadAvailablePackets queries the next size
                        // while still holding the previous lease. Follow the WASAPI packet order:
                        // GetNextPacketSize -> GetBuffer -> ReleaseBuffer, then query again.
                        while (!ct.IsCancellationRequested && reader.GetNextPacketSize() > 0)
                        {
                            using var packet = reader.GetBufferLease(align);
                            if (packet.FrameCount == 0) break;
                            capture!((packet.Flags & AudioClientBufferFlags.Silent) != 0
                                ? silence.AsSpan(0, packet.FrameCount * align) : packet.Buffer);
                        }
                    }
                    else
                    {
                        int padding = client.CurrentPadding;
                        if (eof && padding == 0) break;
                        if (!eof && padding < capacity) eof = Fill(writer!, playback!, capacity - padding, align);
                    }
                }
                cleanExit = true;
            }
            finally
            {
                try { client.Stop(); }
                catch when (!cleanExit || ct.IsCancellationRequested) { } // Preserve original failure or intentional stop.
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (Exception ex) { throw WindowsAudioError.Describe($"{stage} {target}", ex, input); }
    }

    // Resolution only reads endpoint metadata. Supplying an ID must never fall back to a
    // default, even if it is unplugged, disabled, or belongs to the opposite direction.
    private static MMDevice Resolve(MMDeviceEnumerator devices, string? id, DataFlow flow)
    {
        var endpoint = id is null ? devices.GetDefaultAudioEndpoint(flow, Role.Communications) : devices.GetDevice(id);
        try
        {
            if (endpoint.DataFlow != flow)
                throw new IOException($"The selection is not an {(flow == DataFlow.Capture ? "input" : "output")} device. Choose another device in Settings.");
            if (endpoint.State != DeviceState.Active)
                throw new IOException("The selected device is unavailable. Reconnect or enable it, or choose another device in Settings.");
            return endpoint;
        }
        catch { endpoint.Dispose(); throw; }
    }

    private static bool Fill(AudioRenderClient writer, IWaveProvider playback, int frames, int align)
    {
        using var packet = writer.GetBufferLease(frames, align);
        int bytes = playback.Read(packet.Buffer);
        packet.Release(bytes / align);
        return bytes < frames * align;
    }
}

internal static class WindowsAudioError
{
    public static IOException Describe(string stage, Exception cause, bool input)
    {
        string advice = (uint)cause.HResult switch
        {
            0x80070005 when input => "Allow microphone access and desktop apps in Windows Settings → Privacy & security → Microphone.",
            0x80070005 => "Check access to this output in Windows Sound settings.",
            0x80070490 or 0x88890004 or 0x88890026 => "Reconnect the device or choose another voice device in Settings.",
            0x8889000A => "Close applications using this device exclusively, then retry.",
            0x88890010 => "Check that the Windows Audio service is running.",
            0x88890008 => "Check the device's default format in Windows Sound settings or choose another device.",
            _ => "Check the device in Windows Sound settings."
        };
        return new IOException($"{stage}: {cause.Message} {advice} (0x{cause.HResult:X8})", cause);
    }
}
