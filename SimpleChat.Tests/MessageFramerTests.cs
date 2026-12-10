using SimpleChat.Models;
using SimpleChat.Networking;

namespace SimpleChat.Tests;

public class MessageFramerTests
{
    [Fact]
    public void EncodeDecode_TextMessage_RoundTrips()
    {
        var message = new TextMessage
        {
            MessageId = "abc123",
            Text = "Hello **world**",
            CreatedUtc = DateTimeOffset.Parse("2026-01-01T00:00:00Z")
        };

        var frame = MessageFramer.Encode(message);
        Assert.True(frame.Length > 4);

        var length = (frame[0] << 24) | (frame[1] << 16) | (frame[2] << 8) | frame[3];
        var payload = frame.AsSpan(4, length).ToArray();
        var decoded = MessageFramer.Decode(payload);

        var text = Assert.IsType<TextMessage>(decoded);
        Assert.Equal(message.MessageId, text.MessageId);
        Assert.Equal(message.Text, text.Text);
    }

    [Fact]
    public void EncodeDecode_WithEncryption_RoundTrips()
    {
        var cipher = new AesCipher(AesCipher.GenerateKey());
        var message = new AuthAcceptMessage
        {
            PeerId = "peer1",
            DisplayName = "Alice",
            AppVersion = AppRelease.Version
        };

        var frame = MessageFramer.Encode(message, cipher);
        var length = (frame[0] << 24) | (frame[1] << 16) | (frame[2] << 8) | frame[3];
        var payload = frame.AsSpan(4, length).ToArray();
        var decoded = MessageFramer.Decode(payload, cipher);

        var accept = Assert.IsType<AuthAcceptMessage>(decoded);
        Assert.Equal("peer1", accept.PeerId);
        Assert.Equal("Alice", accept.DisplayName);
        Assert.Equal(AppRelease.Version, accept.AppVersion);
    }
}
