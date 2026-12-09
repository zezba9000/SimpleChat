using SimpleChat.Models;

namespace SimpleChat.Services;

internal interface ILiveMediaDevices
{
    bool IsSupported { get; }
    ILiveScreenDevice CreateScreen();
    ILiveVoiceDevice CreateVoice();
}

internal interface ILiveScreenDevice : IDisposable
{
    byte[] CaptureJpeg();
    void Apply(RemoteInput input);
    void ResetInput();
}

internal interface ILiveVoiceDevice : IDisposable
{
    void Start(Action<byte[]> captured, Action<string> failed);
    void Play(byte[] pcm);
}

internal sealed class DesktopLiveMediaDevices(VoiceSettings voice) : ILiveMediaDevices
{
    public bool IsSupported => voice.IsSupported;
    public ILiveScreenDevice CreateScreen() => OperatingSystem.IsWindows()
        ? new WindowsScreenDevice() : throw new PlatformNotSupportedException("Screen sharing requires Windows.");
    public ILiveVoiceDevice CreateVoice() => voice.CreateVoice();
}
