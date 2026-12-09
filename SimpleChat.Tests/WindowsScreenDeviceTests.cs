using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Input;
using SimpleChat.Models;
using SimpleChat.Services;
using SkiaSharp;

namespace SimpleChat.Tests;

// No test opens a Windows desktop, captures display pixels, or calls SendInput.
public sealed class WindowsScreenDeviceTests
{
    [Theory]
    [InlineData(3840, 2160, 1280, 720)]
    [InlineData(3840, 1080, 1280, 360)]
    [InlineData(1080, 1920, 405, 720)]
    [InlineData(800, 600, 800, 600)]
    [InlineData(1600, 1000, 1152, 720)]
    [InlineData(1, 2000, 1, 720)]
    public void CaptureDimensionsPreserveAspectWithinBothLimits(int w, int h, int expectedW, int expectedH) =>
        Assert.Equal((expectedW, expectedH), WindowsDesktop.FrameSize(w, h));

    [Fact]
    public void SyntheticNoiseEncodesWithinFrameBudget()
    {
        using var bitmap = new SKBitmap(1280, 720, SKColorType.Bgra8888, SKAlphaType.Opaque);
        byte[] source = new byte[bitmap.ByteCount];
        new Random(342).NextBytes(source);
        Marshal.Copy(source, 0, bitmap.GetPixels(), source.Length);
        using var pixels = bitmap.PeekPixels();
        var frame = WindowsDesktop.EncodeFrame(pixels);
        Assert.True(LiveLimits.IsValidScreen(frame));
        using var decoded = SKBitmap.Decode(frame);
        Assert.Equal((1280, 720), (decoded.Width, decoded.Height));
    }

    [Theory]
    [InlineData(0, 0, 1920, 1080, 0, 0)]
    [InlineData(1, 1, 3840, 2160, 3839, 2159)]
    [InlineData(0.5, 0.75, 3840, 2160, 1920, 1619)]
    [InlineData(0.1, 0.25, 1440, 2560, 144, 640)]
    [InlineData(0.3, 0.9, 1, 1, 0, 0)]
    public void MouseTargetsPhysicalPrimaryPixels(double x, double y, int w, int h, int px, int py)
    {
        var input = WindowsDesktop.BuildInput(new(RemoteInputKind.Wheel, x, y, -120), true, w, h);
        Assert.Equal(0u, input.Type);
        var mouse = input.Data.Mouse;
        Assert.Equal(0x8801u, mouse.Flags); // absolute move + wheel, not virtual desktop
        Assert.Equal(-120, unchecked((int)mouse.Data));
        Assert.Equal(px, (int)((long)mouse.X * w / 65536));
        Assert.Equal(py, (int)((long)mouse.Y * h / 65536));
        var release = WindowsDesktop.BuildInput(new(RemoteInputKind.MiddleUp), false, 0, 0);
        Assert.Equal(64u, release.Data.Mouse.Flags); // cleanup doesn't warp the cursor
    }

    [Theory]
    [InlineData(PhysicalKey.A, 0x1E, false)]
    [InlineData(PhysicalKey.Z, 0x2C, false)]
    [InlineData(PhysicalKey.Digit9, 0x0A, false)]
    [InlineData(PhysicalKey.F10, 0x44, false)]
    [InlineData(PhysicalKey.ShiftRight, 0x36, false)]
    [InlineData(PhysicalKey.ControlLeft, 0x1D, false)]
    [InlineData(PhysicalKey.ControlRight, 0x1D, true)]
    [InlineData(PhysicalKey.AltRight, 0x38, true)]
    [InlineData(PhysicalKey.MetaLeft, 0x5B, true)]
    [InlineData(PhysicalKey.Enter, 0x1C, false)]
    [InlineData(PhysicalKey.NumPadEnter, 0x1C, true)]
    [InlineData(PhysicalKey.ArrowUp, 0x48, true)]
    public void PhysicalKeysUseWindowsScans(PhysicalKey key, ushort scan, bool extended)
    {
        foreach (var kind in new[] { RemoteInputKind.KeyDown, RemoteInputKind.KeyUp })
        {
            var input = WindowsDesktop.BuildInput(new(kind, Value: (int)key), false, 0, 0);
            Assert.Equal(1u, input.Type);
            Assert.Equal(0, input.Data.Key.VirtualKey);
            Assert.Equal(scan, input.Data.Key.Scan);
            Assert.Equal(8u | (extended ? 1u : 0u) | (kind == RemoteInputKind.KeyUp ? 2u : 0u), input.Data.Key.Flags);
        }
    }

    [Fact]
    public void NativeStructuresMatchProcessAbi()
    {
        Assert.Equal(IntPtr.Size == 4 ? 28 : 40, Marshal.SizeOf<WindowsDesktopNative.Input>());
        Assert.Equal(IntPtr.Size, (int)Marshal.OffsetOf<WindowsDesktopNative.Input>("Data"));
        Assert.Equal(40, Marshal.SizeOf<WindowsDesktopNative.BitmapInfoHeader>());
        Assert.Equal(40, Marshal.SizeOf<WindowsDesktopNative.MonitorInfo>());
    }

    [Fact]
    public void CaptureAndInputFailClosedIfDesktopIsUnavailable()
    {
        var desktop = new FakeDesktop { Interactive = false };
        using var device = new WindowsScreenDevice(desktop);
        Assert.Throws<UnauthorizedAccessException>(device.CaptureJpeg);
        Assert.Throws<UnauthorizedAccessException>(() => device.Apply(new(RemoteInputKind.LeftDown)));
        Assert.Equal(0, desktop.Captures);
        Assert.Empty(desktop.Sent);
        desktop.Interactive = true;
        desktop.OnCapture = () => desktop.Interactive = false;
        Assert.Throws<UnauthorizedAccessException>(device.CaptureJpeg); // Lock during capture discards the frame.
    }

    [Fact]
    public void FailedDownsAndUnmatchedUpsDoNotBecomeOwned()
    {
        var desktop = new FakeDesktop();
        using var device = new WindowsScreenDevice(desktop);
        device.Apply(new(RemoteInputKind.LeftUp));
        device.Apply(new(RemoteInputKind.Move, double.NaN, 0.1));
        device.Apply(new(RemoteInputKind.RightDown, 1.01, 0.1));
        device.Apply(new(RemoteInputKind.KeyDown, Value: int.MaxValue));
        desktop.Fail = RemoteInputKind.MiddleDown;
        Assert.Throws<Win32Exception>(() => device.Apply(new(RemoteInputKind.MiddleDown)));
        device.ResetInput();
        Assert.Empty(desktop.Sent);
    }

    [Fact]
    public void ResetAndDisposeOnlyReleaseSuccessfullyHeldInputs()
    {
        var desktop = new FakeDesktop();
        using var device = new WindowsScreenDevice(desktop);
        var shift = new RemoteInput(RemoteInputKind.KeyDown, Value: (int)PhysicalKey.ShiftRight);
        var shiftUp = shift with { Kind = RemoteInputKind.KeyUp };
        device.Apply(shift);
        device.Apply(shift);
        device.Apply(new(RemoteInputKind.RightDown, 1, 0.5));
        device.Apply(new(RemoteInputKind.MiddleDown, 0.25, 0.5));
        device.Apply(new(RemoteInputKind.MiddleUp, 0.25, 0.5));
        desktop.Sent.Clear();
        desktop.Fail = RemoteInputKind.RightUp;
        Assert.Throws<InvalidOperationException>(() => device.Apply(new(RemoteInputKind.Reset)));
        Assert.Equal([(shiftUp, false)], desktop.Sent); // One blocked release doesn't strand the rest.
        desktop.Interactive = false;
        Assert.Throws<InvalidOperationException>(device.ResetInput);
        Assert.Throws<InvalidOperationException>(() => device.Apply(shift));
        Assert.Single(desktop.Sent);
        desktop.Interactive = true;
        desktop.Fail = null;
        device.Dispose();
        device.Dispose();
        Assert.Equal([(shiftUp, false), (new RemoteInput(RemoteInputKind.RightUp), false)], desktop.Sent);
        Assert.Throws<ObjectDisposedException>(() => device.Apply(shift));
        Assert.Throws<ObjectDisposedException>(device.CaptureJpeg);
    }

    [Fact]
    public async Task InputCleanupDoesNotWaitForJpegCapture()
    {
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var desktop = new FakeDesktop { OnCapture = () =>
        {
            entered.Set();
            if (!finish.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        } };
        using var device = new WindowsScreenDevice(desktop);
        var frame = Task.Run(device.CaptureJpeg);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            device.Apply(new(RemoteInputKind.LeftDown));
            device.ResetInput();
            Assert.Equal([(new RemoteInput(RemoteInputKind.LeftDown), true),
                          (new RemoteInput(RemoteInputKind.LeftUp), false)], desktop.Sent);
        }
        finally { finish.Set(); }
        Assert.Equal(new byte[] { 1 }, await frame);
    }

    private sealed class FakeDesktop : IWindowsDesktop
    {
        public bool Interactive = true;
        public int Captures;
        public Action? OnCapture;
        public RemoteInputKind? Fail;
        public List<(RemoteInput, bool)> Sent { get; } = [];
        public bool IsInteractive() => Interactive;
        public byte[] CapturePrimary() { Captures++; OnCapture?.Invoke(); return [1]; }
        public void Send(RemoteInput input, bool positionPointer)
        {
            Assert.True(Interactive);
            if (input.Kind == Fail) throw new Win32Exception();
            Sent.Add((input, positionPointer));
        }
    }
}
