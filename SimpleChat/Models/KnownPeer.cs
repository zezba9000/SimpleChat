namespace SimpleChat.Models;

public sealed class KnownPeer
{
    public required string PeerId { get; init; }
    public required string DisplayName { get; set; }
    public string? LastHost { get; set; }
    public int? LastPort { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
}
