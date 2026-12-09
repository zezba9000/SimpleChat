using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleChat.Views;

public partial class DeleteChatDialog : Window
{
    public DeleteChatDialog()
    {
        InitializeComponent();
        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
    private void OnDelete(object? sender, RoutedEventArgs e) => Close(true);
}
