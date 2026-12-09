using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleChat.Services;

internal enum NotificationCue { Message, FileRequest }

internal sealed class NotificationSounds(Func<NotificationCue, CancellationToken, Task> play, CancellationToken lifetime)
{
    private readonly object _gate = new();
    private int _messages;
    private bool _request;
    private Task? _worker;

    // Called on both the socket thread and the UI thread. Only the worker touches audio.
    public Task NotifyAsync(NotificationCue cue)
    {
        lock (_gate)
        {
            if (lifetime.IsCancellationRequested) return Task.CompletedTask;
            if (cue == NotificationCue.FileRequest) _request = true;
            else _messages = Math.Min(4, _messages + 1); // Don't spend minutes playing a reconnect backlog.
            return _worker ??= Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            NotificationCue cue;
            lock (_gate)
            {
                if (lifetime.IsCancellationRequested || (!_request && _messages == 0))
                {
                    _worker = null;
                    return;
                }
                // A prompt takes precedence over queued message chimes.
                if (_request) { cue = NotificationCue.FileRequest; _request = false; }
                else { cue = NotificationCue.Message; _messages--; }
            }
            try { await play(cue, lifetime).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception ex) { Trace.TraceWarning("Notification audio unavailable: {0}", ex.Message); }
        }
    }
}

internal static class NativeNotificationPlayer
{
    public static async Task PlayAsync(NotificationCue cue, CancellationToken ct)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Sounds",
            cue == NotificationCue.FileRequest ? "file-request.wav" : "message.wav");
        if (!File.Exists(path) || ct.IsCancellationRequested) return;
        if (OperatingSystem.IsWindows())
        {
            // SND_FILENAME | SND_NODEFAULT; synchronous on the audio worker.
            PlaySound(path, IntPtr.Zero, 0x00020002);
        }
        else if (OperatingSystem.IsMacOS())
            await TryPlayerAsync("/usr/bin/afplay", path, ct).ConfigureAwait(false);
        else if (OperatingSystem.IsLinux())
        {
            // Resolve through absolute PATH entries, never implicitly execute a file from the working directory.
            var directories = (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin")
                .Split(Path.PathSeparator).Where(Path.IsPathFullyQualified).ToArray();
            foreach (var player in new[] { "pw-play", "paplay", "aplay" })
            {
                var executable = directories.Select(dir => Path.Combine(dir, player)).FirstOrDefault(File.Exists);
                if (executable is not null && await TryPlayerAsync(executable, path, ct).ConfigureAwait(false)) break;
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool PlaySound(string fileName, IntPtr module, uint flags);

    private static async Task<bool> TryPlayerAsync(string player, string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(player) { UseShellExecute = false, ArgumentList = { path } }
        };
        try { if (!process.Start()) return false; }
        catch (Win32Exception) { return false; } // Not installed or not executable. Try the next backend.

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { /* Already exited. */ }
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }
}
