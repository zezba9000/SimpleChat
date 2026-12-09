using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class ClearHistoryDialog : Window
{
    public ClearHistoryDialog()
    {
        InitializeComponent();
        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.Cancel);
    private void OnClearForMe(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.ForMe);
    private void OnClearForEveryone(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.ForEveryone);
}
