using Avalonia.Platform.Storage;

namespace SimpleChat.Services;

/// <summary>Writes only to a destination selected by the recipient, never to the chat's attachment store.</summary>
public static class DirectFileDestinationFactory
{
    public static DirectFileDestination ForPath(string path) => new PendingSave(Path.GetFullPath(path), null);

    // The returned destination owns the picker's handle (also released on construction failure).
    public static DirectFileDestination ForStorageFile(IStorageFile file, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        try
        {
            if (file.TryGetLocalPath() is { } path)
            {
                try { return new PendingSave(Path.GetFullPath(path), file, leaveOpen); }
                catch (UnauthorizedAccessException) { /* sandbox may grant only the target handle */ }
            }
            return new PendingSave(null, file, leaveOpen);
        }
        catch { if (!leaveOpen) file.Dispose(); throw; }
    }

    private sealed class PendingSave : DirectFileDestination
    {
        private readonly IStorageFile? _storageFile;
        private readonly string? _destination;
        private readonly bool _leaveOpen;
        private readonly FileStream _stream;
        private string? _partial;
        private bool _committed, _disposed;

        internal PendingSave(string? destination, IStorageFile? file, bool leaveOpen = false)
        {
            _destination = destination;
            _storageFile = file;
            _leaveOpen = leaveOpen;
            var directory = destination is null ? Path.GetTempPath() : Path.GetDirectoryName(destination)!;
            var partial = Path.Combine(directory, $".simplechat-{Guid.NewGuid():N}.part");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan |
                    (destination is null ? FileOptions.DeleteOnClose : FileOptions.None)
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _stream = new FileStream(partial, options);
            if (destination is not null) _partial = partial;
        }

        public override Stream Stream => _stream;

        public override async Task CommitAsync(CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_committed) return;
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            if (_destination is not null)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // Atomic on the same filesystem: a truncated transfer cannot replace an existing file.
                File.Move(_partial!, _destination, overwrite: true);
                _partial = null;
            }
            else
            {
                // A virtual picker has no rename-by-path operation. Only open
                // it for writing once the complete transfer is ready.
                _stream.Position = 0;
                ct.ThrowIfCancellationRequested();
                await using var target = await _storageFile!.OpenWriteAsync().ConfigureAwait(false);
                if (target.CanSeek) { target.Position = 0; target.SetLength(0); }
                // Finish publishing the accepted bytes even if the socket closes during this copy.
                await _stream.CopyToAsync(target).ConfigureAwait(false);
                await target.FlushAsync().ConfigureAwait(false);
            }
            _committed = true;
        }

        public override async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            try { await _stream.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                try { if (_partial is not null) File.Delete(_partial); }
                finally { if (!_leaveOpen) _storageFile?.Dispose(); }
            }
        }
    }
}
