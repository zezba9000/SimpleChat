using System.Runtime.InteropServices;
using System.Text;

namespace SimpleChat.Services;

internal static class WindowsDesktopNative
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }

    // Let the runtime align the union after 'Type' (offset 4 on x86, 8 on x64).
    // ULONG_PTR is pointer-sized in both MOUSEINPUT and KEYBDINPUT.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Input { public uint Type; public InputUnion Data; }

    [StructLayout(LayoutKind.Explicit)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyInput Key;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nuint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint ExtraInfo; }

    [DllImport("kernel32")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32")] internal static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32")] internal static extern nint GetProcessWindowStation();
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    internal static extern bool GetUserObjectName(nint handle, int index, [Out] StringBuilder name, int size, out int needed);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    internal static extern bool GetUserObjectInt(nint handle, int index, out int value, int size, out int needed);
    [DllImport("wtsapi32", ExactSpelling = true)]
    internal static extern bool WTSQuerySessionInformationW(nint server, int session, int infoClass, out nint info, out uint size);
    [DllImport("wtsapi32")] internal static extern void WTSFreeMemory(nint info);

    [DllImport("user32", SetLastError = true)] internal static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32")] internal static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32", ExactSpelling = true, SetLastError = true)] internal static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32", SetLastError = true)] internal static extern nint GetDC(nint window);
    [DllImport("user32")] internal static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32", SetLastError = true)] internal static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32", SetLastError = true)]
    internal static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint pixels, nint section, uint offset);
    [DllImport("gdi32", SetLastError = true)] internal static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32", SetLastError = true)] internal static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32", SetLastError = true)] internal static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previous);
    [DllImport("gdi32", SetLastError = true)]
    internal static extern bool StretchBlt(nint dest, int x, int y, int w, int h,
        nint source, int sourceX, int sourceY, int sourceW, int sourceH, uint rop);
    [DllImport("gdi32", SetLastError = true)] internal static extern bool GdiFlush();
    [DllImport("gdi32")] internal static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] internal static extern bool DeleteDC(nint dc);
    [DllImport("user32", SetLastError = true)] internal static extern uint SendInput(uint count, ref Input input, int size);
}
