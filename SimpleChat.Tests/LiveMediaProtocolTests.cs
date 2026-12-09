using System.Text;
using System.Text.Json;
using Avalonia.Input;
using SimpleChat.Models;
using SimpleChat.Networking;
using SkiaSharp;

namespace SimpleChat.Tests;

public sealed class LiveMediaProtocolTests
{
    [Fact]
    public void LiveFramesRoundTripWithoutUsingChatMessageIds()
    {
        var session = Guid.NewGuid();
        var grant = Guid.NewGuid();
        var cipher = new AesCipher(AesCipher.GenerateKey());
        var input = new RemoteInput(RemoteInputKind.KeyUp, Value: (int)PhysicalKey.ShiftLeft);
        var packet = new RemoteInputMessage { SessionId = session, ControlId = grant, Input = input };
        var decoded = Assert.IsType<RemoteInputMessage>(MessageFramer.Decode(MessageFramer.Encode(packet, cipher)[4..], cipher));
        Assert.Equal((session, grant, input), (decoded.SessionId, decoded.ControlId, decoded.Input));
        Assert.True(LiveLimits.IsValidInput(input));
        var audio = new VoiceDataMessage { SessionId = session, Data = new byte[640] };
        var voice = Assert.IsType<VoiceDataMessage>(MessageFramer.Decode(MessageFramer.Encode(audio, cipher)[4..], cipher));
        Assert.Equal(audio.Data, voice.Data);
        Assert.True(LiveLimits.IsValidVoice(voice.Data));
    }

    [Fact]
    public void RejectsWrongAudioPacketLengthsAndInvalidInput()
    {
        foreach (var size in new[] { 0, 1, 639, 641, 8192 })
        {
            var raw = $$"""{"type":"LiveVoice","sessionId":"{{Guid.NewGuid()}}","data":"{{Convert.ToBase64String(new byte[size])}}"}""";
            Assert.Throws<JsonException>(() => MessageFramer.Decode(Encoding.UTF8.GetBytes(raw)));
        }
        Assert.False(LiveLimits.IsValidInput(null));
        Assert.False(LiveLimits.IsValidInput(new(RemoteInputKind.Move, double.NaN, 0)));
        Assert.False(LiveLimits.IsValidInput(new(RemoteInputKind.LeftDown, 1.1, 0.1)));
        Assert.False(LiveLimits.IsValidInput(new(RemoteInputKind.KeyDown, Value: int.MaxValue)));
        Assert.False(LiveLimits.IsValidInput(new((RemoteInputKind)234)));
    }

    [Fact]
    public void CheckJpegDimensionsAndFormatBeforeDisplay()
    {
        static byte[] Encode(int width, int height, SKEncodedImageFormat format)
        {
            using var bmp = new SKBitmap(width, height);
            bmp.Erase(SKColors.Crimson);
            using var data = bmp.Encode(format, 80);
            return data.ToArray();
        }
        Assert.True(LiveLimits.IsValidScreen(Encode(1280, 720, SKEncodedImageFormat.Jpeg)));
        Assert.False(LiveLimits.IsValidScreen(Encode(1281, 100, SKEncodedImageFormat.Jpeg)));
        Assert.False(LiveLimits.IsValidScreen(Encode(20, 721, SKEncodedImageFormat.Jpeg)));
        Assert.False(LiveLimits.IsValidScreen(Encode(32, 24, SKEncodedImageFormat.Png)));
        Assert.False(LiveLimits.IsValidScreen([0xff, 0xd8, 0xff, 0xd9]));
    }
}
