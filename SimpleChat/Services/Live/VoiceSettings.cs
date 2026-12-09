using SimpleChat.Persistence;

namespace SimpleChat.Services;

public sealed record VoiceEndpoint(string Id, string Name);
// Null follows Windows' current communications default. Never persist an enumeration index.
public sealed record VoiceSelection(string? InputId = null, string? OutputId = null);
public sealed record VoiceEndpointList(IReadOnlyList<VoiceEndpoint> Inputs, IReadOnlyList<VoiceEndpoint> Outputs,
    string? DefaultInputId, string? DefaultOutputId);

internal interface IVoiceSettings
{
    bool IsSupported { get; }
    VoiceSelection Selection { get; }
    Task SaveAsync(VoiceSelection selection);
    Task<VoiceEndpointList> EnumerateAsync(CancellationToken ct);
    Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct);
    Task TestSpeakersAsync(string? outputId, CancellationToken ct);
}

internal interface IVoicePlatform
{
    bool IsSupported { get; }
    VoiceEndpointList Enumerate();
    ILiveVoiceDevice CreateVoice(VoiceSelection selection);
    Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct);
    Task TestSpeakersAsync(string? outputId, CancellationToken ct);
}

internal sealed class VoiceSettings(AppDatabase database, IVoicePlatform platform) : IVoiceSettings, IAsyncDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _operations = [];
    private Task _lastSave = Task.CompletedTask;
    private bool _closed;

    public bool IsSupported => platform.IsSupported;
    public VoiceSelection Selection => database.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT input_id, output_id FROM voice_settings WHERE id = 1";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new VoiceSelection(row.IsDBNull(0) ? null : row.GetString(0),
            row.IsDBNull(1) ? null : row.GetString(1)) : new VoiceSelection();
    });

    public Task SaveAsync(VoiceSelection selection)
    {
        lock (_operations)
        {
            var previous = _lastSave;
            return _lastSave = Track(token => Task.Run(async () =>
            {
                await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Store(selection);
            }, token), CancellationToken.None, finishOnShutdown: true);
        }
    }

    private void Store(VoiceSelection selection) => database.WithConnection(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO voice_settings (id, input_id, output_id) VALUES (1, $mic, $speakers)";
        cmd.Parameters.AddWithValue("$mic", (object?)selection.InputId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$speakers", (object?)selection.OutputId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

    // Take one snapshot per accepted call. Changing the UI selection cannot reroute an open microphone.
    internal ILiveVoiceDevice CreateVoice()
    {
        Task pending;
        lock (_operations) pending = _lastSave;
        // Called on the media worker. Honor a selection even when the user goes
        // straight from Settings to a call; on a failed save use the last committed route.
        pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
        return platform.CreateVoice(Selection);
    }

    public Task<VoiceEndpointList> EnumerateAsync(CancellationToken ct) =>
        Track(token => Task.Run(platform.Enumerate, token), ct);

    public Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct) =>
        Track(token => Task.Run(() => platform.TestMicrophoneAsync(inputId, level, token), token), ct);

    public Task TestSpeakersAsync(string? outputId, CancellationToken ct) =>
        Track(token => Task.Run(() => platform.TestSpeakersAsync(outputId, token), token), ct);

    // WASAPI activation/enumeration can block. Keep it off the UI thread, and wait
    // for native resources to be released if the app closes in the middle of a test.
    private TTask Track<TTask>(Func<CancellationToken, TTask> queue, CancellationToken ct, bool finishOnShutdown = false)
        where TTask : Task
    {
        lock (_operations)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (!IsSupported) throw new PlatformNotSupportedException("Voice devices require Windows.");
            // A preference change already chosen by the user must commit even when
            // they immediately quit. Only inventory and device tests are cancelled.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(finishOnShutdown ? CancellationToken.None : _lifetime.Token, ct);
            var task = queue(linked.Token);
            _operations.Add(task);
            _ = task.ContinueWith(done =>
            {
                lock (_operations) _operations.Remove(done);
                linked.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (_operations)
        {
            if (_closed) return;
            _closed = true;
            pending = _operations.ToArray();
        }
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _lifetime.Dispose();
    }
}
