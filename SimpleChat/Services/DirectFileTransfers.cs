using SimpleChat.Models;
using SimpleChat.Networking;

namespace SimpleChat.Services;

public sealed record DirectFileOffer(string PeerId, string DisplayName, string FileName, long FileSize);

/// <summary>Stages writes privately; disposing without a successful commit aborts the save.</summary>
public abstract class DirectFileDestination : IAsyncDisposable
{
    public abstract Stream Stream { get; }
    public abstract Task CommitAsync(CancellationToken ct);
    public abstract ValueTask DisposeAsync();
}

// One offer in each direction per authenticated socket. The remote has to
// grant the next credit before a sender can read and queue another chunk.
internal sealed class DirectFileTransfers(PeerConnection peer,
    Func<DirectFileOffer, CancellationToken, Task<DirectFileDestination?>> choose,
    Action<DirectFileOffer, bool>? receiveFinished = null)
{
    private sealed class Outgoing(long id)
    {
        public readonly long Id = id;
        public TaskCompletionSource<DirectFileMessage>? Reply;
        public long ExpectedOffset;
        public bool Offered, EndSent, Aborting, Finished;
    }

    private sealed class Incoming(DirectFileOfferMessage offer, CancellationToken token)
    {
        public readonly DirectFileOfferMessage Offer = offer;
        public readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        public TaskCompletionSource<DirectFileMessage>? Next;
        public Task? CancelCallbacks;
        public long Offset;
        public bool EndReceived, Retiring;
    }

    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(peer.ClosedToken);
    private Outgoing? _outgoing;
    private Incoming? _incoming;
    private long _outgoingId, _incomingId;
    private long? _crossedCancelId;
    private Task _sending = Task.CompletedTask, _receiving = Task.CompletedTask;
    private Task? _stopping;

    public Task<bool> SendAsync(string path, CancellationToken ct) => SendAsync(path, ct, null);

    public Task<bool> SendAsync(string path, CancellationToken ct, Action? onAccepted)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (_stopping is not null || _lifetime.IsCancellationRequested || !peer.IsAuthenticated)
                throw new InvalidOperationException("The peer is not connected.");
            if (!peer.SupportsDirectFiles)
                throw new NotSupportedException("The peer does not support direct file transfers.");
            if (_outgoing is not null)
                throw new InvalidOperationException("A direct file offer is already in progress.");

            var send = _outgoing = new Outgoing(checked(++_outgoingId));
            var task = Task.Run(() => SendCoreAsync(send, path, ct, onAccepted));
            _sending = task;
            return task;
        }
    }

    private async Task<bool> SendCoreAsync(Outgoing send, string path, CancellationToken caller, Action? onAccepted)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _lifetime.Token);
        var ct = linked.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            var name = AttachmentName.PortableLeaf(Path.GetFileName(path));
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                DirectFileChunkMessage.MaxBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var size = input.Length;
            if (!await ExchangeAsync(send, new DirectFileOfferMessage
                { TransferId = send.Id, FileName = name, FileSize = size }, 0, ct).ConfigureAwait(false))
                return false;
            onAccepted?.Invoke();

            long offset = 0;
            byte[] buffer = [];
            while (offset < size)
            {
                var length = (int)Math.Min(DirectFileChunkMessage.MaxBytes, size - offset);
                if (buffer.Length != length) buffer = new byte[length];
                await input.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
                var chunk = new DirectFileChunkMessage { TransferId = send.Id, Offset = offset, Data = buffer };
                offset += length;
                if (!await ExchangeAsync(send, chunk, offset, ct).ConfigureAwait(false))
                    return false;
            }
            if (input.Length != size) throw new IOException("The source file changed during the transfer.");
            return await ExchangeAsync(send, new DirectFileEndMessage { TransferId = send.Id }, null, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (peer.ClosedToken.IsCancellationRequested && !caller.IsCancellationRequested)
        {
            throw new IOException("The peer disconnected before confirming the file transfer.", ex);
        }
        finally
        {
            lock (_gate)
            {
                if (send.Offered && !send.Finished && !peer.ClosedToken.IsCancellationRequested)
                {
                    // The caller can leave immediately; retain only the occupied
                    // slot until the peer has retired its prompt/staging stream.
                    send.Aborting = true;
                    // End already authorizes commit. The caller can stop
                    // waiting for its result, but cannot undo that decision.
                    if (!send.EndSent) TryNotify(new DirectFileCancelMessage { TransferId = send.Id });
                }
                else _outgoing = null;
            }
        }
    }

    private async Task<bool> ExchangeAsync(Outgoing send, DirectFileMessage frame, long? nextOffset, CancellationToken ct)
    {
        Task written;
        Task<DirectFileMessage> reply;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (send.Finished) return false;
            send.Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            reply = send.Reply.Task;
            written = peer.QueueDirectFile(frame);
            send.Offered = true;
            send.EndSent = nextOffset is null;
            send.ExpectedOffset = nextOffset ?? -1;
        }
        // A claimed credit alone does not establish that the socket writer
        // has serialized this buffer. Never mutate it while it is queued.
        await written.WaitAsync(ct).ConfigureAwait(false);
        var result = await reply.WaitAsync(ct).ConfigureAwait(false);
        if (result is DirectFileResultMessage { SaveFailed: true })
            throw new IOException("The recipient could not save the file.");
        return result is DirectFileReadyMessage or DirectFileResultMessage { Committed: true };
    }

    // Called on the socket receive loop. Unrelated chat frames fall through.
    // A protocol violation throws just like an invalid handshake/file frame,
    // terminating this socket and canceling both workers.
    public bool Handle(ProtocolMessage message)
    {
        if (message is not DirectFileMessage frame) return false;
        lock (_gate)
        {
            if (_stopping is not null || _lifetime.IsCancellationRequested) return true;
            if (!peer.IsAuthenticated || !peer.SupportsDirectFiles || frame.TransferId <= 0)
                throw InvalidFrame();
            switch (frame)
            {
                case DirectFileOfferMessage offer:
                    if (_incoming is not null || offer.TransferId <= _incomingId || offer.FileSize < 0)
                        throw InvalidFrame();
                    ValidateName(offer.FileName);
                    _incomingId = offer.TransferId;
                    _crossedCancelId = null;
                    var incoming = _incoming = new Incoming(offer, _lifetime.Token);
                    _receiving = Task.Run(() => ReceiveCoreAsync(incoming));
                    break;

                case DirectFileReadyMessage ready:
                    if (_outgoing is not { Finished: false, EndSent: false, Reply: not null } waiting ||
                        waiting.Id != ready.TransferId || ready.Offset != waiting.ExpectedOffset ||
                        !waiting.Reply.TrySetResult(ready))
                        throw InvalidFrame();
                    break;

                case DirectFileResultMessage result:
                    if (_outgoing is not { Finished: false, Offered: true } send || send.Id != result.TransferId ||
                        (result.Committed && (!send.EndSent || result.SaveFailed)))
                        throw InvalidFrame();
                    send.Finished = true;
                    send.Reply!.TrySetResult(result);
                    if (send.Aborting) _outgoing = null;
                    break;

                case DirectFileCancelMessage cancel:
                    if (_crossedCancelId == cancel.TransferId)
                        _crossedCancelId = null; // Decline and cancel crossed on the wire.
                    else if (_incoming is { EndReceived: false, CancelCallbacks: null } active &&
                        active.Offer.TransferId == cancel.TransferId)
                        active.CancelCallbacks = active.Retiring ? Task.CompletedTask : active.Cancellation.CancelAsync();
                    else throw InvalidFrame();
                    break;

                case DirectFileChunkMessage or DirectFileEndMessage:
                    if (_incoming is not { Next: not null, CancelCallbacks: null, Retiring: false } receive ||
                        receive.Offer.TransferId != frame.TransferId)
                        throw InvalidFrame();
                    var remaining = receive.Offer.FileSize - receive.Offset;
                    if (frame is DirectFileChunkMessage chunk)
                    {
                        if (chunk.Data is not { Length: > 0 and <= DirectFileChunkMessage.MaxBytes } ||
                            chunk.Offset != receive.Offset || chunk.Data.Length > remaining)
                            throw InvalidFrame();
                    }
                    else
                    {
                        if (remaining != 0) throw InvalidFrame();
                        receive.EndReceived = true;
                    }
                    receive.Next.SetResult(frame);
                    receive.Next = null; // No more frames until the next credit.
                    break;
                default: throw InvalidFrame();
            }
        }
        return true;
    }

    private async Task ReceiveCoreAsync(Incoming receive)
    {
        var offer = receive.Offer;
        var ct = receive.Cancellation.Token;
        var prompt = new DirectFileOffer(peer.RemotePeerId!, peer.RemoteDisplayName ?? peer.RemotePeerId!,
            AttachmentName.PortableLeaf(offer.FileName), offer.FileSize);
        bool accepted = false, committed = false, failed = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            await using var destination = await choose(prompt, ct).ConfigureAwait(false);
            if (destination is null) return;
            accepted = true;
            var stream = destination.Stream;
            while (true)
            {
                Task written;
                Task<DirectFileMessage> next;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    receive.Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    next = receive.Next.Task;
                    written = peer.QueueDirectFile(new DirectFileReadyMessage { TransferId = offer.TransferId, Offset = receive.Offset });
                }
                await written.WaitAsync(ct).ConfigureAwait(false);
                var frame = await next.WaitAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (frame is DirectFileChunkMessage chunk)
                {
                    await stream.WriteAsync(chunk.Data, ct).ConfigureAwait(false);
                    receive.Offset += chunk.Data.Length;
                    continue;
                }
                await stream.FlushAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                await destination.CommitAsync(ct).ConfigureAwait(false);
                committed = true;
                break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // A picker, write, flush, commit, or disposal failure is local to
            // this offer. The destination owns rollback of an uncommitted save.
            System.Diagnostics.Trace.TraceWarning("Direct file save interrupted ({0}).", ex.GetType().Name);
            failed = !committed;
        }
        finally
        {
            Task? callbacks;
            lock (_gate)
            {
                receive.Retiring = true;
                callbacks = receive.CancelCallbacks;
            }
            try { if (callbacks is not null) await callbacks.ConfigureAwait(false); }
            catch (AggregateException ex) { System.Diagnostics.Trace.TraceWarning("Canceling a file offer: {0}", ex.GetType().Name); }
            finally { receive.Cancellation.Dispose(); }
            // End this worker's notifications before retiring its slot so
            // StopAsync also joins them if another offer follows immediately.
            if (accepted || failed)
            {
                try { receiveFinished?.Invoke(prompt, committed); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Reporting file result: {0}", ex.GetType().Name); }
            }
            lock (_gate)
            {
                if (!committed && !receive.EndReceived && receive.CancelCallbacks is null)
                    _crossedCancelId = offer.TransferId;
                _incoming = null;
                TryNotify(new DirectFileResultMessage { TransferId = offer.TransferId, Committed = committed, SaveFailed = failed });
            }
        }
    }

    private void TryNotify(DirectFileMessage frame)
    {
        if (peer.ClosedToken.IsCancellationRequested) return;
        try { _ = peer.QueueDirectFile(frame); }
        catch (IOException) { /* closed between checking the token and queuing */ }
    }

    private static void ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Any(char.IsControl))
            throw new InvalidDataException("The direct file offer needs a plain file name.");
    }

    private static InvalidDataException InvalidFrame() => new("Unexpected direct file frame.");

    public Task StopAsync()
    {
        lock (_gate)
            return _stopping ??= StopCoreAsync(_receiving, _sending);
    }

    private async Task StopCoreAsync(Task receiving, Task sending)
    {
        try
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException ex) { System.Diagnostics.Trace.TraceWarning("Stopping direct files: {0}", ex.GetType().Name); }
            try { await sending.ConfigureAwait(false); }
            catch { /* SendAsync reports its failure to its caller. */ }
            await receiving.ConfigureAwait(false);
        }
        finally { _lifetime.Dispose(); }
    }
}
