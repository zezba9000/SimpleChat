using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class ChatView : UserControl
{
    public ChatView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is ChatSessionViewModel vm)
        {
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(ChatSessionViewModel.IsConnected) or null)
                    UpdateConnectionStatus();
            };
        }
        UpdateConnectionStatus();
    }

    private void UpdateConnectionStatus()
    {
        if (ConnectionStatus is null)
            return;
        if (DataContext is ChatSessionViewModel vm)
            ConnectionStatus.Text = vm.IsConnected ? "Connected" : "Offline";
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not ChatSessionViewModel vm)
            return;
        if (!e.DataTransfer.Contains(DataFormat.File))
            return;

        var file = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        var path = file?.TryGetLocalPath();
        if (path is null)
            return;

        await vm.SendDroppedFileAsync(path);
    }
}
