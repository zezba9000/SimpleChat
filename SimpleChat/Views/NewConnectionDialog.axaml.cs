using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleChat.Views;

public partial class NewConnectionDialog : Window
{
    public NewConnectionDialog()
    {
        InitializeComponent();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private void OnConnect(object? sender, RoutedEventArgs e) =>
        Close(string.IsNullOrWhiteSpace(EndpointBox.Text) ? null : EndpointBox.Text.Trim());
}
