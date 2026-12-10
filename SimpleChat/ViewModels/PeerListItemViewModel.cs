using CommunityToolkit.Mvvm.ComponentModel;
using SimpleChat.Models;

namespace SimpleChat.ViewModels;

public partial class PeerListItemViewModel(KnownPeer peer) : ViewModelBase
{
    public KnownPeer Peer { get; } = peer;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeerHint))]
    private string _displayName = peer.DisplayName;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status))]
    private bool _isOnline;

    public string Status => IsOnline ? "Online" : "Offline";

    public string PeerHint => $"{DisplayName}\nPeer ID: {Peer.PeerId}";
}
