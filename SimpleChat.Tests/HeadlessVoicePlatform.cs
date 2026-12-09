using SimpleChat.Services;

namespace SimpleChat.Tests;

// Headless windows can navigate to Settings even in tests unrelated to voice.
// Never enumerate the workstation's devices from a UI test.
internal sealed class HeadlessVoicePlatform : IVoicePlatform
{
    public bool IsSupported => false;
    public VoiceEndpointList Enumerate() => throw new NotSupportedException();
    public ILiveVoiceDevice CreateVoice(VoiceSelection selection) => throw new NotSupportedException();
    public Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task TestSpeakersAsync(string? outputId, CancellationToken ct) => throw new NotSupportedException();
}
