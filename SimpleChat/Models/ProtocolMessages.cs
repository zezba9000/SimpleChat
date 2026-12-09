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
[JsonDerivedType(typeof(DeleteMessage), "DeleteMessage")]
[JsonDerivedType(typeof(PingMessage), "Ping")]
[JsonDerivedType(typeof(PongMessage), "Pong")]
public abstract class ProtocolMessage
{
}

public sealed class AuthHelloMessage : ProtocolMessage
{
    public required string PeerId { get; init; }
    public required string DisplayName { get; init; }
    public required string SessionKeyBase64 { get; init; }
}

public sealed class AuthAcceptMessage : ProtocolMessage
{
    public required string PeerId { get; init; }
    public required string DisplayName { get; init; }
}

public sealed class AuthDenyMessage : ProtocolMessage
{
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

public sealed class DeleteMessage : ProtocolMessage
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
