using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleChat.Views;

public partial class IncomingConnectionDialog : Window
{
    public IncomingConnectionDialog()
    {
        InitializeComponent();
    }

    private void OnDeny(object? sender, RoutedEventArgs e) => Close(false);

    private void OnAccept(object? sender, RoutedEventArgs e) => Close(true);
}
