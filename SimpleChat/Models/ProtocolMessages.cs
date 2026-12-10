using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleChat.Models;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AuthHelloMessage), "AuthHello")]
[JsonDerivedType(typeof(AuthAcceptMessage), "AuthAccept")]
[JsonDerivedType(typeof(AuthDenyMessage), "AuthDeny")]
[JsonDerivedType(typeof(TextMessage), "Text")]
[JsonDerivedType(typeof(ImageMessage), "Image")]
[JsonDerivedType(typeof(FileStartMessage), "FileStart")]
[JsonDerivedType(typeof(FileChunkMessage), "FileChunk")]
[JsonDerivedType(typeof(FileEndMessage), "FileEnd")]
[JsonDerivedType(typeof(DirectFileOfferMessage), "DirectFileOffer")]
[JsonDerivedType(typeof(DirectFileReadyMessage), "DirectFileReady")]
[JsonDerivedType(typeof(DirectFileChunkMessage), "DirectFileChunk")]
[JsonDerivedType(typeof(DirectFileEndMessage), "DirectFileEnd")]
[JsonDerivedType(typeof(DirectFileCancelMessage), "DirectFileCancel")]
[JsonDerivedType(typeof(DirectFileResultMessage), "DirectFileResult")]
[JsonDerivedType(typeof(LiveSignalMessage), "LiveSignal")]
[JsonDerivedType(typeof(ScreenDataMessage), "LiveScreen")]
[JsonDerivedType(typeof(VoiceDataMessage), "LiveVoice")]
[JsonDerivedType(typeof(RemoteInputMessage), "LiveInput")]
[JsonDerivedType(typeof(DeleteMessage), "DeleteMessage")]
[JsonDerivedType(typeof(DeleteReceiptMessage), "DeleteReceipt")]
[JsonDerivedType(typeof(HistoryOffer), "HistoryOffer")]
[JsonDerivedType(typeof(HistoryRequest), "HistoryRequest")]
[JsonDerivedType(typeof(MessageReceipt), "Receipt")]
[JsonDerivedType(typeof(PingMessage), "Ping")]
[JsonDerivedType(typeof(PongMessage), "Pong")]
public abstract class ProtocolMessage
{
}

public sealed class AuthHelloMessage : ProtocolMessage
{
    // Missing on older releases. Leave null on deserialization so the handshake fails closed.
    public string? AppVersion { get; init; }
    public required string PeerId { get; init; }
    public required string DisplayName { get; init => field = DisplayNames.ForPeer(value); }
    public required string SessionKeyBase64 { get; init; }
    // Older clients omit these. The observed source IP, never a peer-supplied
    // hostname, is used with the port appropriate for the route.
    public int? ListenPort { get; init; }
    public int? PublicPort { get; init; }
    public string? ExpectedPeerId { get; init; }
    public bool SupportsReceipts { get; init; }
    public bool SupportsDeleteReceipts { get; init; }
    public bool SupportsHistorySync { get; init; }
    public bool SupportsDirectFiles { get; init; }
    public int LiveMediaVersion { get; init; }

    public int? ReconnectPortFor(IPAddress observedAddress)
    {
        var address = observedAddress.IsIPv4MappedToIPv6 ? observedAddress.MapToIPv4() : observedAddress;
        var bytes = address.GetAddressBytes();
        bool local = IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal ||
            (bytes.Length == 4 && bytes switch
            {
                [10, ..] or [172, >= 16 and <= 31, ..] or [192, 168, ..] => true,
                [169, 254, ..] or [100, >= 64 and <= 127, ..] => true,
                _ => false
            });
        if (!local && PublicPort is > 0 and <= 65535)
            return PublicPort;
        return ListenPort is > 0 and <= 65535 ? ListenPort : null;
    }
}

public sealed class AuthAcceptMessage : ProtocolMessage
{
    public string? AppVersion { get; init; }
    public required string PeerId { get; init; }
    public required string DisplayName { get; init => field = DisplayNames.ForPeer(value); }
    public bool SupportsReceipts { get; init; }
    public bool SupportsDeleteReceipts { get; init; }
    public bool SupportsHistorySync { get; init; }
    public bool SupportsDirectFiles { get; init; }
    public int LiveMediaVersion { get; init; }
}

public sealed class AuthDenyMessage : ProtocolMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VersionMismatch { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AppVersion { get; init; }
}

public sealed class TextMessage : ProtocolMessage
{
    public required string MessageId { get; init; }
    public required string Text { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class ImageMessage : ProtocolMessage
{
    public required string MessageId { get; init; }
    public required string MimeType { get; init; }
    public required string DataBase64 { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class FileStartMessage : ProtocolMessage
{
    public required string TransferId { get; init; }
    public required string MessageId { get; init; }
    public required string FileName { get; init; }
    public long FileSize { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed class FileChunkMessage : ProtocolMessage
{
    public required string TransferId { get; init; }
    public int Sequence { get; init; }
    public required string DataBase64 { get; init; }
}

public sealed class FileEndMessage : ProtocolMessage
{
    public required string TransferId { get; init; }
}

// These IDs increase independently in each direction and have no meaning
// outside this socket. They are never chat message IDs or replay requests.
public abstract class DirectFileMessage : ProtocolMessage
{
    public required long TransferId { get; init; }
}

public sealed class DirectFileOfferMessage : DirectFileMessage
{
    public required string FileName { get; init; }
    public required long FileSize { get; init; }
}

// Offset zero accepts the offer. Each subsequent credit is sent only after
// the previous chunk has reached the destination stream.
public sealed class DirectFileReadyMessage : DirectFileMessage
{
    public required long Offset { get; init; }
}

public sealed class DirectFileChunkMessage : DirectFileMessage
{
    internal const int MaxBytes = 64 * 1024;
    public required long Offset { get; init; }
    [JsonConverter(typeof(DirectFileChunkConverter))]
    public required byte[] Data { get; init; }
}

internal sealed class DirectFileChunkConverter : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        const int maxEncodedLength = (DirectFileChunkMessage.MaxBytes + 2) / 3 * 4;
        if (reader.TokenType != JsonTokenType.String ||
            (reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length) > maxEncodedLength ||
            !reader.TryGetBytesFromBase64(out var bytes) || bytes.Length is 0 or > DirectFileChunkMessage.MaxBytes)
            throw new JsonException("Invalid direct file chunk.");
        return bytes;
    }

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options) =>
        writer.WriteBase64StringValue(value);
}

public sealed class DirectFileEndMessage : DirectFileMessage { }
public sealed class DirectFileCancelMessage : DirectFileMessage { }

public sealed class DirectFileResultMessage : DirectFileMessage
{
    public required bool Committed { get; init; }
    public bool SaveFailed { get; init; }
}

public sealed class DeleteMessage : ProtocolMessage
{
    public required string MessageId { get; init; }
}

public sealed class DeleteReceiptMessage : ProtocolMessage
{
    public required string MessageId { get; init; }
}

// Payload-free inventory, scoped to the authenticated conversation.
public sealed class HistoryOffer : ProtocolMessage
{
    internal const int PageSize = 128;
    public bool Deletions { get; init; }
    public required string[] Ids { get; init; }
}

public sealed class HistoryRequest : ProtocolMessage
{
    public required string[] Ids { get; init; }
}

public sealed class MessageReceipt : ProtocolMessage
{
    public required string MessageId { get; init; }
}

public sealed class PingMessage : ProtocolMessage
{
    public long TimestampUtcTicks { get; init; }
}

public sealed class PongMessage : ProtocolMessage
{
    public long TimestampUtcTicks { get; init; }
}
