using SimpleChat.Models;
using SimpleChat.Networking;

namespace SimpleChat.Services;

/// <summary>Ephemeral, socket-scoped calls. Neither invitations nor permissions survive a disconnect.</summary>
public sealed partial class LiveMediaService
{
    private static readonly LiveSessionState Idle = new(Guid.Empty, LivePhase.Idle, false, ControlPhase.Off);
    private readonly TimeSpan _inviteTimeout;
    private readonly object _gate = new();
    private readonly ILiveMediaDevices _devices;
    private readonly Dictionary<string, Link> _links = new();
    private readonly Dictionary<LiveKind, Session> _sessions = new();
    private readonly HashSet<Task> _work = new();
    private bool _shutdown;

    internal LiveMediaService(ILiveMediaDevices devices) : this(devices, TimeSpan.FromSeconds(45)) { }

    internal LiveMediaService(ILiveMediaDevices devices, TimeSpan inviteTimeout) =>
        (_devices, _inviteTimeout) = (devices, inviteTimeout);

    public event Action<string>? Changed;
    public event Action<string, Guid, byte[]>? ScreenFrame;
    public event Action<string, string>? Notice;
    public Func<LiveInvite, CancellationToken, Task<bool>>? ConfirmAsync { get; set; }

    public bool Available(string peerId)
    {
        lock (_gate) return _links.TryGetValue(peerId, out var link) && Usable(link);
    }

    public LiveSessionState State(string peerId, LiveKind kind)
    {
        lock (_gate)
            return _sessions.TryGetValue(kind, out var s) && s.Link.Id == peerId && Usable(s.Link)
                ? new(s.Id, s.Phase, s.Initiator, s.Control) : Idle;
    }

    internal void Attach(PeerConnection peer)
    {
        if (!_devices.IsSupported || !peer.IsAuthenticated || !peer.SupportsLiveMedia || peer.RemotePeerId is not { } id)
            return;
        lock (_gate)
        {
            if (_shutdown || peer.ClosedToken.IsCancellationRequested) return;
            if (_links.TryGetValue(id, out var old))
            {
                if (old.Peer == peer) return;
                DetachLocked(old);
            }
            var link = new Link(peer, id);
            _links.Add(id, link);
            TrackLocked(Task.Run(() => WriteLoopAsync(link)));
        }
        NotifyChanged(id);
    }

    internal void Detach(PeerConnection peer)
    {
        if (peer.RemotePeerId is not { } id) return;
        lock (_gate)
        {
            if (!_links.TryGetValue(id, out var link) || link.Peer != peer) return;
            DetachLocked(link);
        }
        NotifyChanged(id);
    }

    private void DetachLocked(Link link)
    {
        _links.Remove(link.Id);
        foreach (var s in _sessions.Values.Where(s => s.Link == link).ToArray())
            EndLocked(s);
        while (link.Signals.TryDequeue(out var pending)) pending.Written?.TrySetCanceled();
        link.Ready.Writer.TryComplete();
    }

    internal Task ShutdownAsync()
    {
        lock (_gate)
        {
            _shutdown = true;
            foreach (var link in _links.Values.ToArray()) DetachLocked(link);
            return Task.WhenAll(_work);
        }
    }

    public Task StartAsync(string peerId, LiveKind kind)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        Task written;
        lock (_gate)
        {
            if (!_links.TryGetValue(peerId, out var link) || !Usable(link))
                throw new InvalidOperationException("This peer is not available for live media.");
            if (_sessions.ContainsKey(kind))
                throw new InvalidOperationException(kind == LiveKind.Screen
                    ? "A screen share is already open." : "A voice call is already open.");
            if (link.Offers.Count >= 4096)
                throw new InvalidOperationException("Reconnect to start another live session.");
            var s = new Session(link, kind, Guid.NewGuid(), true);
            link.Offers.Add(s.Id);
            _sessions.Add(kind, s);
            BeginDecisionLocked(s, control: false);
            written = SignalLocked(s, LiveSignal.Offer, wait: true);
        }
        NotifyChanged(peerId);
        return written;
    }

    public Task StopAsync(string peerId, LiveKind kind) => StopAsync(peerId, kind, null);

    // UI commands identify the session displayed when the command was created.
    // Check under the same lock as the change: a reconnect can replace it between UI events.
    internal Task StopAsync(string peerId, LiveKind kind, Guid? expectedSession)
    {
        Task stopped;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(kind, out var s) || s.Link.Id != peerId ||
                (expectedSession.HasValue && s.Id != expectedSession)) return Task.CompletedTask;
            var end = SignalLocked(s, LiveSignal.End, wait: true);
            EndLocked(s);
            stopped = Task.WhenAll(end, s.Worker);
        }
        NotifyChanged(peerId);
        return stopped;
    }

    public Task RequestControlAsync(string peerId) => RequestControlAsync(peerId, null);

    internal Task RequestControlAsync(string peerId, Guid? expectedSession)
    {
        Task written;
        lock (_gate)
        {
            var s = _sessions.GetValueOrDefault(LiveKind.Screen);
            if (expectedSession.HasValue && (s is null || s.Link.Id != peerId || s.Id != expectedSession))
                return Task.CompletedTask;
            if (s is null || s.Link.Id != peerId || s.Initiator ||
                !ActiveLocked(s) || s.Control != ControlPhase.Off)
                throw new InvalidOperationException("Control can only be requested while viewing a shared screen.");
            s.RequestId = s.NextRequestId();
            s.Control = ControlPhase.Requested;
            BeginDecisionLocked(s, control: true);
            written = SignalLocked(s, LiveSignal.ControlRequest, s.RequestId, wait: true);
        }
        NotifyChanged(peerId);
        return written;
    }

    public Task ReleaseControlAsync(string peerId) => ReleaseControlAsync(peerId, null);

    internal Task ReleaseControlAsync(string peerId, Guid? expectedSession)
    {
        Task released;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(LiveKind.Screen, out var s) || s.Link.Id != peerId || s.Control == ControlPhase.Off ||
                (expectedSession.HasValue && s.Id != expectedSession))
                return Task.CompletedTask;
            released = ReleaseLocked(s, notifyPeer: true, wait: true);
        }
        NotifyChanged(peerId);
        return released;
    }

    public bool TrySendInput(string peerId, Guid sessionId, RemoteInput input)
    {
        if (!LiveLimits.IsValidInput(input)) return false;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(LiveKind.Screen, out var s) || s.Link.Id != peerId || s.Id != sessionId ||
                !ActiveLocked(s) || s.Initiator || s.Control != ControlPhase.Granted)
                return false;
            if (s.Input.TryAdd(input))
            {
                s.Link.Wake();
                return true;
            }
            // Silently dropping a key-up could leave keys/buttons held on the sharer.
            ReleaseLocked(s, notifyPeer: true);
        }
        Inform(peerId, "Remote control was released because input could not keep up.");
        NotifyChanged(peerId);
        return false;
    }

    internal void Receive(PeerConnection peer, LiveMessage message)
    {
        if (peer.RemotePeerId is not { } id || message.SessionId == Guid.Empty) return;
        bool changed;
        lock (_gate)
        {
            if (!_links.TryGetValue(id, out var link) || link.Peer != peer || !Usable(link)) return;
            if (message is LiveSignalMessage signal)
                changed = ReceiveSignalLocked(link, signal);
            else
                changed = ReceiveDataLocked(link, message);
        }
        if (!changed) return;
        if (message is LiveSignalMessage { Kind: LiveKind.Voice, Signal: LiveSignal.End, AudioDeviceFailed: true })
            Inform(id, "The other person's audio device failed. Ask them to test their microphone and speakers in Settings.");
        NotifyChanged(id);
    }

    private bool ReceiveSignalLocked(Link link, LiveSignalMessage m)
    {
        if (!Enum.IsDefined(m.Kind) || !Enum.IsDefined(m.Signal)) return false;
        var control = m.Signal is LiveSignal.ControlRequest or LiveSignal.ControlGrant or LiveSignal.ControlRelease;
        if (control != (m.ControlId != Guid.Empty) || (control && m.Kind != LiveKind.Screen)) return false;
        _sessions.TryGetValue(m.Kind, out var s);
        if (m.Signal == LiveSignal.Offer)
        {
            // Never reopen a consumed remote offer on this socket. Bound replay bookkeeping
            // without evicting old IDs and inadvertently making their grants valid again.
            if (link.Offers.Contains(m.SessionId)) return false;
            if (link.Offers.Count >= 4096)
            {
                QueueSignalLocked(link, m.SessionId, m.Kind, LiveSignal.End);
                return false;
            }
            link.Offers.Add(m.SessionId);
            if (s is not null)
            {
                // Crossed starts pick the same offer at both ends. The loser must still
                // explicitly accept the winner's direction (especially for screen sharing).
                if (s.Link != link || s.Phase != LivePhase.Outgoing || m.SessionId.CompareTo(s.Id) >= 0)
                {
                    QueueSignalLocked(link, m.SessionId, m.Kind, LiveSignal.End);
                    return false;
                }
                SignalLocked(s, LiveSignal.End);
                EndLocked(s);
                if (!Usable(link)) return true;
            }
            s = new Session(link, m.Kind, m.SessionId, false);
            _sessions.Add(m.Kind, s);
            BeginDecisionLocked(s, control: false);
            return true;
        }

        if (s is null || s.Link != link || s.Id != m.SessionId) return false;
        switch (m.Signal)
        {
            case LiveSignal.End:
                EndLocked(s);
                return true;
            case LiveSignal.Accept when s.Phase == LivePhase.Outgoing:
                ActivateLocked(s);
                return true;
            case LiveSignal.ControlRequest when ActiveLocked(s) && s.Initiator:
                if (!s.RememberControl(m.ControlId)) return false;
                if (s.Control != ControlPhase.Off)
                {
                    SignalLocked(s, LiveSignal.ControlRelease, m.ControlId);
                    return false;
                }
                s.RequestId = m.ControlId;
                s.Control = ControlPhase.Requested;
                BeginDecisionLocked(s, control: true);
                return true;
            case LiveSignal.ControlGrant when ActiveLocked(s) && !s.Initiator &&
                s.Control == ControlPhase.Requested && IsGrantFor(s.RequestId, m.ControlId):
                ClearDecisionLocked(s);
                s.ControlId = m.ControlId;
                s.Control = ControlPhase.Granted;
                return true;
            case LiveSignal.ControlRelease when ActiveLocked(s) && s.Control != ControlPhase.Off &&
                (s.ControlId == m.ControlId || s.RequestId == m.ControlId):
                ReleaseLocked(s, notifyPeer: false);
                return true;
            default:
                return false;
        }
    }

    // At most one decision per session: the share/call itself, then (for screen)
    // a separate control decision. Even a dialog that ignores cancellation cannot
    // hold the slot or apply its late answer to a replacement session or grant.
    private void BeginDecisionLocked(Session s, bool control)
    {
        var decision = new CancellationTokenSource(_inviteTimeout);
        s.Decision = decision;
        var ask = control ? s.Initiator : !s.Initiator;
        TrackLocked(Task.Run(() => DecideAsync(s, decision, ask, control)));
    }

    private async Task DecideAsync(Session s, CancellationTokenSource decision, bool ask, bool control)
    {
        bool approved = false;
        string? error = null;
        var token = decision.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!ask)
                await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            else if (ConfirmAsync is { } confirm)
                approved = await confirm(new(s.Link.Id, s.Link.Peer.RemoteDisplayName ?? s.Link.Id, s.Kind, control), token)
                    .WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { error = ex.Message; }

        lock (_gate)
        {
            if (_sessions.GetValueOrDefault(s.Kind) != s || s.Decision != decision || !Usable(s.Link)) return;
            if (token.IsCancellationRequested)
            {
                approved = false;
                error = "The live invitation timed out.";
            }
            if (control && approved)
            {
                ClearDecisionLocked(s);
                s.ControlId = NewGrant(s.RequestId);
                s.Control = ControlPhase.Granted;
                SignalLocked(s, LiveSignal.ControlGrant, s.ControlId);
            }
            else if (control)
                ReleaseLocked(s, notifyPeer: true);
            else if (approved)
            {
                // The socket writer prioritizes this signal over all device frames.
                SignalLocked(s, LiveSignal.Accept);
                if (Usable(s.Link)) ActivateLocked(s);
            }
            else
            {
                SignalLocked(s, LiveSignal.End);
                EndLocked(s);
            }
        }
        if (error is not null) Inform(s.Link.Id, error);
        NotifyChanged(s.Link.Id);
    }

    private static void ClearDecisionLocked(Session s)
    {
        var decision = s.Decision;
        s.Decision = null;
        if (decision is not null) _ = decision.CancelAsync(); // dialog callbacks must never run under _gate
    }

    private void ActivateLocked(Session s)
    {
        ClearDecisionLocked(s);
        s.Phase = LivePhase.Active;
        s.Worker = Task.Run(() => RunMediaAsync(s));
        TrackLocked(s.Worker);
    }

    private Task ReleaseLocked(Session s, bool notifyPeer, bool wait = false)
    {
        var id = s.Control == ControlPhase.Granted ? s.ControlId : s.RequestId;
        ClearDecisionLocked(s);
        s.Control = ControlPhase.Off;
        s.ControlId = Guid.Empty;
        s.RequestId = Guid.Empty;
        s.Input.Clear();
        Task reset = Task.CompletedTask;
        if (s.Initiator)
        {
            s.NeedsReset = true;
            if (wait)
                reset = (s.ResetDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            s.WakeScreen();
        }
        var sent = notifyPeer ? SignalLocked(s, LiveSignal.ControlRelease, id, wait) : Task.CompletedTask;
        return wait ? Task.WhenAll(reset, sent) : sent;
    }

    private void EndLocked(Session s)
    {
        if (_sessions.GetValueOrDefault(s.Kind) != s) return;
        _sessions.Remove(s.Kind);
        ClearDecisionLocked(s);
        s.Input.Clear();
        _ = s.Lifetime.CancelAsync();
    }

    private bool ActiveLocked(Session s) =>
        _sessions.GetValueOrDefault(s.Kind) == s && s.Phase == LivePhase.Active && Usable(s.Link);

    private static bool Usable(Link link) => !link.Overloaded && !link.Peer.ClosedToken.IsCancellationRequested;

    private void TrackLocked(Task task)
    {
        _work.Add(task);
        _ = task.ContinueWith(done =>
        {
            lock (_gate) _work.Remove(done);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // Subscribers marshal to their chosen UI context; a closed/faulty UI must not tear down TCP chat.
    private void NotifyChanged(string id)
    {
        try { Changed?.Invoke(id); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("{0}", ex.Message); }
    }

    private void Inform(string id, string message)
    {
        try { Notice?.Invoke(id, message); } catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("{0}", ex.Message); }
    }
}
