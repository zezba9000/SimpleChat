using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class ChatView : UserControl
{
    public ChatView()
    {
        InitializeComponent();
        Composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        MessageList.ItemsView.CollectionChanged += OnMessagesChanged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Follow new messages only while reading the latest ones.
        if (e.Action == NotifyCollectionChangedAction.Reset ||
            (e.Action == NotifyCollectionChangedAction.Add && Timeline.ScrollBarMaximum.Y - Timeline.Offset.Y <= 2))
            Dispatcher.UIThread.Post(Timeline.ScrollToEnd, DispatcherPriority.Loaded);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        // Enter and Return share a key code. Leave modified keys and IME
        // composition to the native multiline TextBox.
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None ||
            DataContext is not ChatSessionViewModel session ||
            Composer.FindDescendantOfType<TextPresenter>()?.PreeditText is { Length: > 0 })
            return;

        e.Handled = true;
        if (session.SendTextCommand.CanExecute(null))
            session.SendTextCommand.Execute(null);
    }

    private async void OnCopyMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ChatMessageViewModel message }
            && DataContext is ChatSessionViewModel session)
            await session.CopyMessageAsync(message);
    }

    private async void OnDeleteMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatMessageViewModel message }
            || DataContext is not ChatSessionViewModel session || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var dialog = new DeleteMessageDialog { DataContext = session };
        var choice = await dialog.ShowDialog<DeleteMessageChoice>(owner);
        await session.DeleteMessageAsync(message, choice);
    }

    private async void OnClearHistory(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ChatSessionViewModel session || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var dialog = new ClearHistoryDialog { DataContext = session };
        session.ClearHistory(await dialog.ShowDialog<DeleteMessageChoice>(owner));
    }

    private async void OnSaveAttachment(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatMessageViewModel message }
            && DataContext is ChatSessionViewModel session && TopLevel.GetTopLevel(this) is { } owner)
            await session.SaveAttachmentAsAsync(message, owner.StorageProvider.SaveFilePickerAsync);
    }

    private void OnOpenImage(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ChatMessageViewModel { Image: not null } message }
            && TopLevel.GetTopLevel(this) is Window owner)
            new ImageViewerWindow { DataContext = message }.Show(owner);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DataContext is ChatSessionViewModel && e.DataTransfer.Contains(DataFormat.File)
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
