using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using SimpleChat.Models;

namespace SimpleChat.Services;

public sealed partial class LiveMediaService
{
    private static readonly TimeSpan ScreenInterval = TimeSpan.FromMilliseconds(200);
    // A replacement session may be accepted while the previous device is winding down.
    // Do not open the next device before the previous owner has reset and disposed it.
    private readonly SemaphoreSlim _screenDevice = new(1, 1), _voiceDevice = new(1, 1);

    private sealed class Session(Link link, LiveKind kind, Guid id, bool initiator)
    {
        internal readonly Link Link = link;
        internal readonly LiveKind Kind = kind;
        internal readonly Guid Id = id;
        internal readonly bool Initiator = initiator;
        internal LivePhase Phase = initiator ? LivePhase.Outgoing : LivePhase.Incoming;
        internal ControlPhase Control;
        internal Guid RequestId, ControlId;
        private int _nextRequest;
        internal Guid NextRequestId() => new(checked(++_nextRequest), 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        private readonly HashSet<Guid> _requests = [];
        internal bool RememberControl(Guid id) => _requests.Count < 4096 && _requests.Add(id);
        internal readonly CancellationTokenSource Lifetime = new();
        internal CancellationTokenSource? Decision;
        internal Task Worker = Task.CompletedTask;
        internal byte[]? LatestJpeg;
        internal readonly Queue<byte[]> OutgoingAudio = new();
        internal readonly Channel<byte[]> Incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(kind == LiveKind.Screen ? 1 : 4)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        internal readonly Inputs Input = new();
        internal readonly SemaphoreSlim ScreenWake = new(0, 1);
        internal void WakeScreen() { if (ScreenWake.CurrentCount == 0) ScreenWake.Release(); } // producers hold _gate
        internal bool NeedsReset;
        internal TaskCompletionSource? ResetDone;
    }

    // The first four bytes correlate the reply to this viewer's monotonically
    // numbered request within this share. The other 96 bits are created by the
    // sharer ONLY on approval: a viewer can't pre-send input using its request ID.
    private static Guid NewGrant(Guid request)
    {
        Span<byte> bytes = stackalloc byte[16];
        request.TryWriteBytes(bytes);
        Guid grant;
        do { RandomNumberGenerator.Fill(bytes[4..]); grant = new(bytes); } while (grant == request);
        return grant;
    }

    private static bool IsGrantFor(Guid request, Guid grant)
    {
        Span<byte> a = stackalloc byte[16], b = stackalloc byte[16];
        request.TryWriteBytes(a);
        grant.TryWriteBytes(b);
        return request != grant && a[..4].SequenceEqual(b[..4]);
    }

    private bool ReceiveDataLocked(Link link, LiveMessage m)
    {
        var s = _sessions.GetValueOrDefault(m is VoiceDataMessage ? LiveKind.Voice : LiveKind.Screen);
        if (s is null || s.Link != link || s.Id != m.SessionId || !ActiveLocked(s)) return false;
        switch (m)
        {
            case ScreenDataMessage screen when !s.Initiator && screen.Data is { Length: > 0 and <= LiveLimits.MaxScreenBytes }:
                // Codec/dimension validation belongs on the paced viewer worker, not inside the socket/consent lock.
                s.Incoming.Writer.TryWrite(screen.Data);
                break;
            case VoiceDataMessage voice when LiveLimits.IsValidVoice(voice.Data):
                s.Incoming.Writer.TryWrite(voice.Data);
                break;
            case RemoteInputMessage input when s.Initiator && s.Control == ControlPhase.Granted &&
                input.ControlId == s.ControlId && LiveLimits.IsValidInput(input.Input):
                if (!s.Input.TryAdd(input.Input))
                {
                    ReleaseLocked(s, notifyPeer: true);
                    return true;
                }
                s.WakeScreen();
                break;
        }
        return false;
    }

    private async Task RunMediaAsync(Session s)
    {
        var ct = s.Lifetime.Token;
        try
        {
            if (s.Kind == LiveKind.Screen && !s.Initiator)
            {
                await ViewAsync(s, ct).ConfigureAwait(false);
                return;
            }
            var deviceGate = s.Kind == LiveKind.Screen ? _screenDevice : _voiceDevice;
            await deviceGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                lock (_gate) { if (!ActiveLocked(s)) return; }
                if (s.Kind == LiveKind.Screen)
                    await ShareAsync(s, ct).ConfigureAwait(false);
                else
                    await VoiceAsync(s, ct).ConfigureAwait(false);
            }
            finally { deviceGate.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Fail(s, ex.Message); }
        finally
        {
            // ReleaseControl can race End or an initialization failure, even before
            // a screen device was created. At this point nothing remains held by it.
            lock (_gate) s.ResetDone?.TrySetResult();
        }
    }

    private async Task ViewAsync(Session s, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var jpeg = await s.Incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
            if (LiveLimits.IsValidScreen(jpeg))
            {
                lock (_gate) { if (!ActiveLocked(s)) return; }
                ScreenFrame?.Invoke(s.Link.Id, s.Id, jpeg);
            }
            await Task.Delay(ScreenInterval, ct).ConfigureAwait(false);
        }
    }

    private async Task VoiceAsync(Session s, CancellationToken ct)
    {
        using var voice = _devices.CreateVoice();
        ct.ThrowIfCancellationRequested();
        voice.Start(pcm =>
        {
            if (!LiveLimits.IsValidVoice(pcm)) return;
            lock (_gate)
            {
                if (!ActiveLocked(s)) return;
                if (s.OutgoingAudio.Count == 4) s.OutgoingAudio.Dequeue();
                s.OutgoingAudio.Enqueue((byte[])pcm.Clone());
                s.Link.Wake();
            }
        }, message => Fail(s, message));
        while (true)
        {
            var pcm = await s.Incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            // The speaker pulls from a bounded jitter buffer on its hardware
            // clock. A second 20 ms software timer here would accumulate drift.
            voice.Play(pcm);
        }
    }

    private async Task ShareAsync(Session s, CancellationToken ct)
    {
        using var screen = _devices.CreateScreen();
        long lastCapture = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RemoteInput? input;
                bool reset;
                TaskCompletionSource? resetDone;
                lock (_gate)
                {
                    if (!ActiveLocked(s)) return;
                    reset = s.NeedsReset;
                    resetDone = s.ResetDone;
                    s.NeedsReset = false;
                    s.ResetDone = null;
                    input = s.Control == ControlPhase.Granted ? s.Input.Pop() : null;
                }
                if (reset)
                {
                    try { screen.ResetInput(); }
                    catch (Exception ex) { resetDone?.TrySetException(ex); throw; }
                    resetDone?.TrySetResult();
                }
                if (input is not null) screen.Apply(input);

                if (lastCapture == 0 || Stopwatch.GetElapsedTime(lastCapture) >= ScreenInterval)
                {
                    lastCapture = Stopwatch.GetTimestamp();
                    var jpeg = screen.CaptureJpeg();
                    if (!LiveLimits.IsValidScreen(jpeg)) throw new InvalidDataException("Screen capture returned an invalid JPEG.");
                    lock (_gate)
                    {
                        if (!ActiveLocked(s)) return;
                        s.LatestJpeg = jpeg;
                        s.Link.Wake();
                    }
                }
                if (input is not null) continue;
                var remaining = ScreenInterval - Stopwatch.GetElapsedTime(lastCapture);
                if (remaining > TimeSpan.Zero) await s.ScreenWake.WaitAsync(remaining, ct).ConfigureAwait(false);
            }
        }
        finally { screen.ResetInput(); }
    }

    private void Fail(Session s, string message)
    {
        lock (_gate)
        {
            if (!ActiveLocked(s)) return;
            QueueSignalLocked(s.Link, s.Id, s.Kind, LiveSignal.End, audioDeviceFailed: s.Kind == LiveKind.Voice);
            EndLocked(s);
        }
        Inform(s.Link.Id, $"{(s.Kind == LiveKind.Screen ? "Screen sharing" : "Voice call")} stopped: {message}");
        NotifyChanged(s.Link.Id);
    }
}
