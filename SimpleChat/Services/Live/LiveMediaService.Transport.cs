using System.Threading.Channels;
using SimpleChat.Models;
using SimpleChat.Networking;

namespace SimpleChat.Services;

public sealed partial class LiveMediaService
{
    private sealed record Outbound(LiveMessage Frame, TaskCompletionSource? Written = null);

    private sealed class Link(PeerConnection peer, string id)
    {
        internal readonly PeerConnection Peer = peer;
        internal readonly string Id = id;
        internal readonly HashSet<Guid> Offers = [];
        internal readonly Queue<Outbound> Signals = new();
        internal readonly Channel<bool> Ready = Channel.CreateBounded<bool>(1);
        internal bool PreferVoice, Overloaded;
        internal void Wake() => Ready.Writer.TryWrite(true);
    }

    private Task SignalLocked(Session s, LiveSignal signal, Guid controlId = default, bool wait = false) =>
        QueueSignalLocked(s.Link, s.Id, s.Kind, signal, controlId, wait);

    private Task QueueSignalLocked(Link link, Guid id, LiveKind kind, LiveSignal signal,
        Guid controlId = default, bool wait = false, bool audioDeviceFailed = false)
    {
        if (!Usable(link)) return Task.CompletedTask;
        if (link.Signals.Count >= 64)
        {
            // A peer that stops reading must not grow the chat's ordinary send queue.
            // Finish queued signals in order, then explicitly end each affected session.
            // Disable only this live transport; text/files and other peers are unaffected.
            link.Overloaded = true;
            foreach (var s in _sessions.Values.Where(s => s.Link == link).ToArray())
            {
                link.Signals.Enqueue(new(Signal(s.Id, s.Kind, LiveSignal.End)));
                EndLocked(s);
            }
            link.Signals.Enqueue(new(Signal(id, kind, LiveSignal.End)));
            link.Wake();
            TrackLocked(Task.Run(() =>
            {
                Inform(link.Id, "Live media stopped because the peer could not keep up. Reconnect to try again.");
                NotifyChanged(link.Id);
            }));
            return Task.CompletedTask;
        }
        var written = wait ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        link.Signals.Enqueue(new(Signal(id, kind, signal, controlId, audioDeviceFailed), written));
        link.Wake();
        return written?.Task ?? Task.CompletedTask;
    }

    private static LiveSignalMessage Signal(Guid id, LiveKind kind, LiveSignal signal, Guid controlId = default,
        bool audioDeviceFailed = false) =>
        new() { Kind = kind, Signal = signal, SessionId = id, ControlId = controlId, AudioDeviceFailed = audioDeviceFailed };

    private async Task WriteLoopAsync(Link link)
    {
        Outbound? sending = null;
        var closed = link.Peer.ClosedToken;
        try
        {
            await foreach (var _ in link.Ready.Reader.ReadAllAsync(closed).ConfigureAwait(false))
            {
                while (true)
                {
                    lock (_gate)
                    {
                        if (_links.GetValueOrDefault(link.Id) != link || closed.IsCancellationRequested) return;
                        sending = NextLocked(link);
                    }
                    if (sending is null) break;
                    // Cancellation of a call or control grant must NEVER truncate a TCP frame.
                    await link.Peer.SendImmediateAsync(sending.Frame, closed).ConfigureAwait(false);
                    sending.Written?.TrySetResult();
                    sending = null;
                }
            }
        }
        catch (Exception ex)
        {
            sending?.Written?.TrySetException(ex);
            if (!closed.IsCancellationRequested) Inform(link.Id, $"Live media could not send to the peer: {ex.Message}");
        }
        finally { Detach(link.Peer); }
    }

    private Outbound? NextLocked(Link link)
    {
        if (link.Signals.TryDequeue(out var signal)) return signal;
        var screen = _sessions.GetValueOrDefault(LiveKind.Screen);
        var voice = _sessions.GetValueOrDefault(LiveKind.Voice);
        bool hasVoice = voice?.Link == link && voice.OutgoingAudio.Count > 0;
        if (!link.PreferVoice || !hasVoice)
        {
            if (screen?.Link == link)
            {
                if (screen.LatestJpeg is { } jpeg)
                {
                    screen.LatestJpeg = null;
                    link.PreferVoice = true;
                    return new(new ScreenDataMessage { SessionId = screen.Id, Data = jpeg });
                }
                if (!screen.Initiator && screen.Control == ControlPhase.Granted && screen.Input.Pop() is { } input)
                {
                    link.PreferVoice = true;
                    return new(new RemoteInputMessage { SessionId = screen.Id, ControlId = screen.ControlId, Input = input });
                }
            }
        }
        if (!hasVoice) return null;
        link.PreferVoice = false;
        return new(new VoiceDataMessage { SessionId = voice!.Id, Data = voice.OutgoingAudio.Dequeue() });
    }

    // Consecutive motion can be coalesced, but never move it across a button, key or wheel event.
    private sealed class Inputs
    {
        private readonly RemoteInput?[] _items = new RemoteInput?[64];
        private int _head, _count;

        internal bool TryAdd(RemoteInput input)
        {
            int tail = (_head + _count) % _items.Length;
            int last = (tail + _items.Length - 1) % _items.Length;
            if (_count != 0 && input.Kind == RemoteInputKind.Move && _items[last]?.Kind == RemoteInputKind.Move)
            {
                _items[last] = input;
                return true;
            }
            if (_count == _items.Length) return false;
            _items[tail] = input;
            ++_count;
            return true;
        }

        internal RemoteInput? Pop()
        {
            if (_count == 0) return null;
            var input = _items[_head];
            _items[_head] = null;
            _head = (_head + 1) % _items.Length;
            --_count;
            return input;
        }

        internal void Clear() { Array.Clear(_items); _count = _head = 0; }
    }
}
