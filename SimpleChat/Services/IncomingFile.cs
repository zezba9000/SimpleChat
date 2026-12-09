using SimpleChat.Models;

namespace SimpleChat.Services;

// Each attempt has a new private staging file. A retry never appends to a
// previous attempt, and a duplicate already stored only needs another receipt.
internal sealed class IncomingFile : IDisposable
{
    private readonly FileStartMessage _start;
    private readonly string _name;
    private readonly string? _temp;
    private readonly FileStream? _stream;
    private long _bytes;
    private int _sequence;
    public string MessageId => _start.MessageId;

    public IncomingFile(FileStartMessage start, string directory, bool duplicate)
    {
        if (start.FileSize < 0)
            throw new InvalidDataException("Invalid attachment size.");
        _start = start;
        var basename = Path.GetFileName(start.FileName.Replace('\\', '/'));
        _name = string.Concat(basename.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        if (string.IsNullOrWhiteSpace(_name))
            _name = "attachment";
        if (!duplicate)
        {
            _temp = Path.Combine(directory, $"{Guid.NewGuid():N}.part");
            _stream = new FileStream(_temp, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
        }
    }

    public void Append(FileChunkMessage chunk)
    {
        var bytes = Convert.FromBase64String(chunk.DataBase64);
        if (chunk.Sequence != _sequence++ || bytes.Length > _start.FileSize - _bytes)
            throw new InvalidDataException("Invalid attachment chunk.");
        _stream?.Write(bytes);
        _bytes += bytes.Length;
    }

    public ChatMessage? Finish(string peerId)
    {
        if (_bytes != _start.FileSize)
            throw new InvalidDataException("Incomplete attachment.");
        if (_temp is null)
            return null;
        _stream!.Flush();
        // A legal source filename can already fill a filesystem component.
        // Keep its display name in history, even if the storage name must be shorter.
        var storageName = System.Text.Encoding.UTF8.GetByteCount(_name) <= 210 ? _name : "attachment";
        var path = Path.Combine(Path.GetDirectoryName(_temp)!, $"{Guid.NewGuid():N}_{storageName}");
        File.Move(_temp, path);
        _stream.Dispose();
        return new ChatMessage { Id = MessageId, PeerId = peerId, Direction = MessageDirection.Inbound,
            Type = ChatMessageType.File, FileName = _name, FilePath = path, Body = _name, CreatedUtc = _start.CreatedUtc };
    }

    public void Dispose()
    {
        _stream?.Dispose();
        if (_temp is not null)
            File.Delete(_temp);
    }

    public static void CleanAbandoned(string directory)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.part"))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
                try
                {
                    // Finish moves the temp file before releasing its handle.
                    // Only incomplete attempts from dead sessions can be opened.
                    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    File.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
