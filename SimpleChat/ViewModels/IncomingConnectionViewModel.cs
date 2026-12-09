namespace SimpleChat.ViewModels;

public sealed class IncomingConnectionViewModel
{
    public IncomingConnectionViewModel(string displayName, string peerId)
    {
        DisplayName = displayName;
        PeerId = peerId;
        Prompt = $"{displayName} ({peerId[..Math.Min(8, peerId.Length)]}…) wants to connect.";
    }

    public string DisplayName { get; }
    public string PeerId { get; }
    public string Prompt { get; }
}
