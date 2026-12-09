using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Input;
using SimpleChat.Models;
using SkiaSharp;
using static SimpleChat.Services.WindowsDesktopNative;

namespace SimpleChat.Services;

internal sealed class WindowsDesktop : IWindowsDesktop
{
    public bool IsInteractive()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !Environment.UserInteractive) return false;
        // A disconnected RDP session can still have a "Default" thread desktop.
        // Require an active, unlocked session AND the calling thread's actual input
        // desktop. Do not open/switch to another desktop or change its permissions.
        if (!WTSQuerySessionInformationW(0, -1, 25 /* WTSSessionInfoEx */, out var info, out var length)) return false;
        try
        {
            // WTSINFOEXW.Level, then an 8-byte aligned WTSINFOEX_LEVEL1_W union
            // (contains LARGE_INTEGER) on both Win32 and Win64.
            if (info == 0 || length < 20 || Marshal.ReadInt32(info) != 1 ||
                Marshal.ReadInt32(info, 12) != 0 /* WTSActive */ ||
                Marshal.ReadInt32(info, 16) != 1 /* WTS_SESSIONSTATE_UNLOCK */) return false;
        }
        finally { WTSFreeMemory(info); }

        var threadDesktop = GetThreadDesktop(GetCurrentThreadId());
        return Named(GetProcessWindowStation(), "WinSta0") && Named(threadDesktop, "Default") &&
               GetUserObjectInt(threadDesktop, 6 /* UOI_IO */, out var receivingInput, sizeof(int), out _) &&
               receivingInput != 0;
    }

    private static bool Named(nint handle, string expected)
    {
        var name = new StringBuilder(32);
        return handle != 0 && GetUserObjectName(handle, 2 /* UOI_NAME */, name, name.Capacity * sizeof(char), out _) &&
               name.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    public byte[] CapturePrimary()
    {
        using var dpi = new PhysicalDpiScope();
        var bounds = GetPrimaryBounds();
        var (w, h) = FrameSize(bounds.Width, bounds.Height);
        nint screen = GetDC(0);
        if (screen == 0) throw NativeError("GetDC");
        nint memory = 0, bitmap = 0, old = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0) throw NativeError("CreateCompatibleDC");
            var header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(), Width = w, Height = -h,
                Planes = 1, BitCount = 32 // top-down, tightly packed BGRX
            };
            bitmap = CreateDIBSection(screen, ref header, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) throw NativeError("CreateDIBSection");
            old = SelectObject(memory, bitmap);
            if (old == 0 || old == -1) throw NativeError("SelectObject");
            if (SetStretchBltMode(memory, 4 /* HALFTONE */) == 0 || !SetBrushOrgEx(memory, 0, 0, 0))
                throw NativeError("SetStretchBltMode");
            if (!StretchBlt(memory, 0, 0, w, h, screen, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                    0x40CC0020 /* SRCCOPY | CAPTUREBLT */) || !GdiFlush())
                throw NativeError("StretchBlt");
            using var pixmap = new SKPixmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque), pixels);
            return EncodeFrame(pixmap);
        }
        finally
        {
            if (old != 0 && old != -1) SelectObject(memory, old);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    internal static (int Width, int Height) FrameSize(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new InvalidOperationException("No primary display is available.");
        var scale = Math.Min(1, Math.Min((double)LiveLimits.MaxScreenWidth / width, (double)LiveLimits.MaxScreenHeight / height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    internal static byte[] EncodeFrame(SKPixmap pixmap)
    {
        foreach (var quality in (ReadOnlySpan<int>)[78, 60, 40, 20, 1])
        {
            using var bytes = pixmap.Encode(SKEncodedImageFormat.Jpeg, quality);
            if (bytes is null) throw new IOException("Could not encode the captured display.");
            if (bytes.Size is > 0 and <= LiveLimits.MaxScreenBytes) return bytes.ToArray();
        }
        throw new IOException("The captured display could not fit in a screen frame.");
    }

    public void Send(RemoteInput input, bool positionPointer)
    {
        using var dpi = new PhysicalDpiScope();
        var bounds = positionPointer ? GetPrimaryBounds() : default;
        var packet = BuildInput(input, positionPointer, bounds.Width, bounds.Height);
        if (SendInput(1, ref packet, Marshal.SizeOf<Input>()) != 1)
            throw NativeError("SendInput (Windows may block input to an elevated window)");
    }

    internal static Input BuildInput(RemoteInput input, bool positionPointer, int width, int height)
    {
        if (input.Kind is RemoteInputKind.KeyDown or RemoteInputKind.KeyUp)
        {
            var scan = WindowsKeyCodes.ScanCode((PhysicalKey)input.Value);
            if (scan == 0) throw new ArgumentOutOfRangeException(nameof(input));
            return new Input { Type = 1, Data = new() { Key = new()
            {
                Scan = (ushort)(scan & 0xFF),
                Flags = 8u /* SCANCODE */ | (scan > 255 ? 1u : 0u) /* EXTENDEDKEY */ |
                        (input.Kind == RemoteInputKind.KeyUp ? 2u : 0u)
            } } };
        }
        uint flags = input.Kind switch
        {
            RemoteInputKind.Move => 0, RemoteInputKind.LeftDown => 2, RemoteInputKind.LeftUp => 4,
            RemoteInputKind.RightDown => 8, RemoteInputKind.RightUp => 16,
            RemoteInputKind.MiddleDown => 32, RemoteInputKind.MiddleUp => 64, RemoteInputKind.Wheel => 0x800,
            _ => throw new ArgumentOutOfRangeException(nameof(input))
        };
        // MOVE | ABSOLUTE, intentionally *without* VIRTUALDESK: Windows maps these
        // to the current primary display regardless of other monitors' origins.
        return new Input { Data = new() { Mouse = new()
        {
            Flags = flags | (positionPointer ? 0x8001u : 0u),
            X = positionPointer ? PrimaryAbsolute(input.X, width) : 0,
            Y = positionPointer ? PrimaryAbsolute(input.Y, height) : 0,
            Data = input.Kind == RemoteInputKind.Wheel ? unchecked((uint)input.Value) : 0,
        } } };
    }

    internal static int PrimaryAbsolute(double fraction, int extent)
    {
        if (extent <= 0 || !double.IsFinite(fraction) || fraction is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(fraction));
        var pixel = Math.Round(fraction * (extent - 1), MidpointRounding.AwayFromZero);
        // Aim at the center of the pixel's bin in Win32's [0, 65535] absolute space.
        return Math.Min(65535, (int)((pixel + 0.5) * 65536 / extent));
    }

    private static Rect GetPrimaryBounds()
    {
        var monitor = MonitorFromPoint(default, 1 /* MONITOR_DEFAULTTOPRIMARY */);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfoW(monitor, ref info) || info.Monitor.Width <= 0 || info.Monitor.Height <= 0)
            throw NativeError("GetMonitorInfo");
        return info.Monitor;
    }

    private readonly struct PhysicalDpiScope : IDisposable
    {
        private readonly nint _previous;
        public PhysicalDpiScope()
        {
            _previous = SetThreadDpiAwarenessContext(-4 /* PER_MONITOR_AWARE_V2 */);
            if (_previous == 0) throw NativeError("SetThreadDpiAwarenessContext");
        }
        public void Dispose() => SetThreadDpiAwarenessContext(_previous);
    }

    private static Win32Exception NativeError(string operation) =>
        new(Marshal.GetLastPInvokeError(), $"{operation} failed on the sharing desktop.");
}
