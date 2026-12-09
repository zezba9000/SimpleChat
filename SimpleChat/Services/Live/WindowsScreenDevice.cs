using System.ComponentModel;
using Avalonia.Input;
using SimpleChat.Models;

namespace SimpleChat.Services;

// The session owner grants consent and owns this instance for one sharing session.
// Constructing it does not open the desktop or start an input/capture worker.
internal sealed class WindowsScreenDevice(IWindowsDesktop desktop) : ILiveScreenDevice
{
    public WindowsScreenDevice() : this(new WindowsDesktop()) { }

    private readonly object _inputLock = new();
    private readonly List<RemoteInput> _releases = [];
    private bool _resetPending;
    private volatile bool _disposed;

    public byte[] CaptureJpeg()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireInteractive();
        var image = desktop.CapturePrimary();
        // Discard the frame if the desktop changed or sharing ended during capture.
        RequireInteractive();
        ObjectDisposedException.ThrowIf(_disposed, this);
        return image;
    }

    public void Apply(RemoteInput input)
    {
        lock (_inputLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_resetPending || input.Kind == RemoteInputKind.Reset)
            {
                ReleaseHeld();
                if (input.Kind == RemoteInputKind.Reset) return;
            }

            var kind = input.Kind;
            var key = kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp;
            if (key && WindowsKeyCodes.ScanCode((PhysicalKey)input.Value) == 0) return;
            if (!key && (!double.IsFinite(input.X) || input.X is < 0 or > 1 ||
                         !double.IsFinite(input.Y) || input.Y is < 0 or > 1)) return;

            var releaseKind = kind switch
            {
                RemoteInputKind.LeftDown or RemoteInputKind.LeftUp => RemoteInputKind.LeftUp,
                RemoteInputKind.RightDown or RemoteInputKind.RightUp => RemoteInputKind.RightUp,
                RemoteInputKind.MiddleDown or RemoteInputKind.MiddleUp => RemoteInputKind.MiddleUp,
                RemoteInputKind.KeyDown or RemoteInputKind.KeyUp => RemoteInputKind.KeyUp,
                _ => (RemoteInputKind?)null
            };
            if (releaseKind is null && kind is not (RemoteInputKind.Move or RemoteInputKind.Wheel)) return;
            var release = releaseKind.HasValue ? new RemoteInput(releaseKind.Value, Value: key ? input.Value : 0) : null;
            bool held = release is not null && _releases.Contains(release);
            if (releaseKind == kind && !held) return; // Never send an unsolicited up event.
            if (!key && held && releaseKind != kind) return;

            RequireInteractive();
            desktop.Send(input, positionPointer: !key);
            if (release is not null)
            {
                if (releaseKind == kind) _releases.Remove(release);
                else if (!held) _releases.Add(release); // Track successful downs only; allow key repeats.
            }
        }
    }

    public void ResetInput()
    {
        lock (_inputLock) ReleaseHeld();
    }

    public void Dispose()
    {
        lock (_inputLock)
        {
            _disposed = true;
            ReleaseHeld(bestEffort: true);
        }
    }

    private void RequireInteractive()
    {
        if (!desktop.IsInteractive())
            throw new UnauthorizedAccessException("Sharing requires the active user's normal Windows desktop.");
    }

    private void ReleaseHeld(bool bestEffort = false)
    {
        for (int i = _releases.Count - 1; i >= 0; --i)
        {
            if (!desktop.IsInteractive()) break; // No cleanup injection on lock/UAC/disconnect.
            try
            {
                desktop.Send(_releases[i], positionPointer: false);
                _releases.RemoveAt(i);
            }
            catch (Win32Exception) { } // UIPI can refuse an up. Still attempt the remaining releases.
            catch (UnauthorizedAccessException) { break; }
        }
        _resetPending = _releases.Count != 0;
        if (_resetPending && !bestEffort)
            throw new InvalidOperationException("Windows blocked release of held sharing input.");
    }
}

internal interface IWindowsDesktop
{
    bool IsInteractive();
    byte[] CapturePrimary();
    void Send(RemoteInput input, bool positionPointer);
}
