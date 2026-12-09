using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class DeleteMessageDialog : Window
{
    public DeleteMessageDialog()
    {
        InitializeComponent();
        Opened += (_, _) => CancelButton.Focus();
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.Cancel);
    private void OnDeleteForMe(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.ForMe);
    private void OnDeleteForEveryone(object? sender, RoutedEventArgs e) => Close(DeleteMessageChoice.ForEveryone);
}
