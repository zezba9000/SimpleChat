namespace SimpleChat.Models;

public enum MessageDirection
{
    Outbound = 0,
    Inbound = 1
}

public enum ChatMessageType
{
    Text = 0,
    Image = 1,
    File = 2
}

public sealed class ChatMessage
{
    public required string Id { get; init; }
    public required string PeerId { get; init; }
    public MessageDirection Direction { get; init; }
    public ChatMessageType Type { get; init; }
    public string? Body { get; set; }
    public string? FilePath { get; set; }
    public string? FileName { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public bool IsPending { get; set; }
}
