using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SimpleChat.Models;

namespace SimpleChat.Views;

public partial class LiveInviteDialog : Window
{
    public LiveInviteDialog()
    {
        InitializeComponent();
        Opened += (_, _) => Decline.Focus();
    }

    internal async Task<bool> ShowInviteAsync(Window owner, LiveInvite invite, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || (invite.IsControlRequest && invite.Kind != LiveKind.Screen)) return false;
        var name = string.IsNullOrWhiteSpace(invite.DisplayName) ? invite.PeerId : invite.DisplayName;
        (Title, Heading.Text, Detail.Text, Accept.Content) = invite switch
        {
            { IsControlRequest: true } => ("Remote control request", $"{name} wants to control your screen",
                "Allow this peer to use your mouse and keyboard during this screen share? You can revoke control at any time.",
                "Allow control"),
            { Kind: LiveKind.Screen } => ("Screen sharing invitation", $"{name} wants to share their screen",
                "Accept to view their screen in a separate window. This does not share your own screen or microphone.",
                "View screen"),
            _ => ("Incoming voice call", $"{name} is calling",
                "Answer to share microphone audio in both directions. Your screen is not shared.", "Answer call")
        };
        using var dismiss = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close(false);
        }));
        return await ShowDialog<bool>(owner) && !ct.IsCancellationRequested;
    }

    private void OnAccept(object? sender, RoutedEventArgs e) => Close(true);
    private void OnDecline(object? sender, RoutedEventArgs e) => Close(false);
}
