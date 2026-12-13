using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

public enum DeleteMessageChoice { Cancel, ForMe, ForEveryone }

public partial class ChatSessionViewModel : ViewModelBase
{
    private readonly ChatAppService _app;
    private readonly Func<Window?> _getWindow;
    private readonly Action<string>? _reportDirectFileStatus;
    private bool _detached;

    public ChatSessionViewModel(ChatAppService app, KnownPeer peer, Func<Window?> getWindow,
        Action<string>? reportDirectFileStatus = null)
    {
        _app = app;
        _getWindow = getWindow;
        _reportDirectFileStatus = reportDirectFileStatus;
        Peer = peer;
        DisplayName = peer.DisplayName;
        PeerId = peer.PeerId;

        // Subscribe first: a peer may send immediately after reconnect. The
        // posted notification is deduplicated against this history snapshot.
        _app.MessageAdded += OnMessageAdded;
        _app.MessageSent += OnMessageSent;
        _app.MessageDeleted += OnMessageDeleted;
        foreach (var message in _app.History.GetForPeer(peer.PeerId))
            Messages.Add(new ChatMessageViewModel(message, DisplayName));
        IsConnected = _app.Connections.GetConnection(peer.PeerId)?.IsConnected == true;
    }

    public KnownPeer Peer { get; }
    public string PeerId { get; }

    [ObservableProperty]
    private string _displayName;

    partial void OnDisplayNameChanged(string value)
    {
        foreach (var message in Messages) message.UpdatePeerName(value);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendTextCommand))]
    private string _composerText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStatus))]
    private bool _isConnected;

    public string ConnectionStatus => IsConnected ? "Connected" : "Offline";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    private string? _actionError;

    public bool HasActionError => !string.IsNullOrEmpty(ActionError);

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

    public void SetConnected(bool connected)
    {
        IsConnected = connected;
        // A replacement connection can negotiate different capabilities.
        SendDirectFileCommand.NotifyCanExecuteChanged();
    }

    private void OnMessageAdded(object? sender, ChatMessage message)
    {
        if (message.PeerId != PeerId)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (_detached || Messages.Any(m => m.Id == message.Id))
                return;

            // A receipt, local cancellation or clear can commit before this
            // callback runs. Never recreate the bubble from a stale event.
            var stored = _app.History.GetMessage(message.Id, PeerId);
            if (stored is not null)
            {
                // Put a delayed/repaired message in its original place in the
                // open chat, using the same ordering as a freshly loaded history.
                int lo = 0, hi = Messages.Count;
                while (lo < hi)
                {
                    var mid = lo + (hi - lo) / 2;
                    var other = Messages[mid].Message;
                    int cmp = other.CreatedUtc.CompareTo(stored.CreatedUtc);
                    if (cmp < 0 || (cmp == 0 && string.CompareOrdinal(other.Id, stored.Id) < 0)) lo = mid + 1;
                    else hi = mid;
                }
                Messages.Insert(lo, new ChatMessageViewModel(stored, DisplayName));
            }
        });
    }

    private void OnMessageSent(object? sender, (string PeerId, string MessageId) sent)
    {
        if (sent.PeerId != PeerId)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_detached && Messages.FirstOrDefault(m => m.Id == sent.MessageId) is { } existing)
                existing.MarkSent();
        });
    }

    private void OnMessageDeleted(object? sender, string messageId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Legacy deletion notifications have no peer ID. Identical IDs in
            // other conversations must not remove this peer's bubble.
            if (!_detached && Messages.FirstOrDefault(m => m.Id == messageId) is { } existing
                && _app.History.GetMessage(messageId, PeerId) is null)
                Messages.Remove(existing);
        });
    }

    private bool CanSendText() => !string.IsNullOrWhiteSpace(ComposerText);

    [RelayCommand(CanExecute = nameof(CanSendText))]
    private async Task SendTextAsync()
    {
        var draft = ComposerText;
        if (string.IsNullOrWhiteSpace(draft))
            return;

        ActionError = null;
        try
        {
            await _app.SendTextAsync(PeerId, draft);
            if (ComposerText == draft)
                ComposerText = string.Empty;
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't queue the message: {ex.Message}";
        }
    }

    public async Task SendDroppedFileAsync(string path)
    {
        ActionError = null;
        try
        {
            await _app.SendFileAsync(PeerId, path);
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't share the file: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task AttachFileAsync()
    {
        var window = _getWindow();
        if (window is null)
            return;

        ActionError = null;
        try
        {
            var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Share a file",
                AllowMultiple = false
            });
            if (files.FirstOrDefault() is not { } file)
                return;
            if (file.TryGetLocalPath() is { } path)
                await SendDroppedFileAsync(path);
            else
                ActionError = "Choose a file stored on this device.";
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't open the file picker: {ex.Message}";
        }
    }

    private bool CanSendDirectFile() => IsConnected && _app.CanSendDirectFile(PeerId);

    [RelayCommand(CanExecute = nameof(CanSendDirectFile))]
    private Task SendDirectFileAsync() => _getWindow() is { } owner
        ? PickAndSendDirectFileAsync(owner.StorageProvider.OpenFilePickerAsync)
        : Task.CompletedTask;

    internal async Task PickAndSendDirectFileAsync(Func<FilePickerOpenOptions, Task<IReadOnlyList<IStorageFile>>> pick)
    {
        if (!CanSendDirectFile() || _app.Connections.GetConnection(PeerId) is not { } connection)
            return;

        var ct = connection.ClosedToken;
        try
        {
            using var file = await PickDirectSourceAsync(pick, ct);
            if (file is null) return;
            ct.ThrowIfCancellationRequested();
            if (file.TryGetLocalPath() is not { } path)
            {
                _reportDirectFileStatus?.Invoke("Couldn’t send the file. Choose a file stored on this device.");
                return;
            }

            var name = file.Name;
            _reportDirectFileStatus?.Invoke($"Waiting for {DisplayName} to accept {name}…");
            bool accepted = false;
            bool finished = false;
            void OnAccepted()
            {
                accepted = true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!finished) _reportDirectFileStatus?.Invoke($"Sending {name} to {DisplayName}…");
                });
            }
            try
            {
                var saved = await _app.SendDirectFileAsync(PeerId, path, ct, onAccepted: OnAccepted);
                _reportDirectFileStatus?.Invoke(saved ? $"Transfer complete: {DisplayName} received {name}."
                    : !accepted ? $"{DisplayName} declined {name}."
                    : $"Transfer failed: {DisplayName} couldn’t save {name}.");
            }
            finally { finished = true; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _reportDirectFileStatus?.Invoke($"File transfer stopped: {DisplayName} disconnected.");
        }
        catch (OperationCanceledException) { } // User cancelled the source picker.
        catch (Exception ex)
        {
            _reportDirectFileStatus?.Invoke($"Couldn’t send the file to {DisplayName}: {ex.Message}");
        }
    }

    private static async Task<IStorageFile?> PickDirectSourceAsync(
        Func<FilePickerOpenOptions, Task<IReadOnlyList<IStorageFile>>> pick, CancellationToken ct)
    {
        // The native picker has no cancellation token. Stop the send immediately
        // on disconnect, releasing any handle that the picker returns afterward.
        ct.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<IStorageFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = ct.Register(() => result.TrySetCanceled(ct));
        _ = PickAsync();
        return await result.Task;

        async Task PickAsync()
        {
            try
            {
                var files = await pick(new FilePickerOpenOptions { Title = "Send a file directly", AllowMultiple = false });
                if (!result.TrySetResult(files.FirstOrDefault()))
                    foreach (var file in files) file.Dispose();
            }
            catch (Exception ex) { result.TrySetException(ex); }
        }
    }

    internal async Task SaveAttachmentAsAsync(ChatMessageViewModel message,
        Func<FilePickerSaveOptions, Task<IStorageFile?>> pickDestination, CancellationToken ct = default)
    {
        if (!message.IsAttachment || message.Message.PeerId != PeerId)
            return;

        ActionError = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var destination = await pickDestination(AttachmentSave.PickerOptions(message.Message));
            if (destination is not null)
                await AttachmentSave.WriteAsync(() => _app.OpenAttachment(message.Id, PeerId), destination, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ActionError = $"Couldn't save the attachment: {ex.Message}";
        }
    }

    internal async Task CopyMessageAsync(ChatMessageViewModel message)
    {
        if (!message.IsText || message.Text is not { } markdown || !Messages.Contains(message))
            return;

        ActionError = null;
        try
        {
            var clipboard = _getWindow()?.Clipboard ?? throw new InvalidOperationException("Clipboard unavailable.");
            // Render the full source, not the possibly collapsed preview.
            var data = await Task.Run(() => MessageClipboard.Create(markdown));
            await clipboard.SetDataAsync(data);
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't copy the message: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task PasteImageAsync()
    {
        var window = _getWindow();
        if (window?.Clipboard is null)
            return;

        ActionError = null;
        try
        {
            using var image = await window.Clipboard.TryGetBitmapAsync();
            if (image is null)
            {
                ActionError = "There is no image on the clipboard.";
                return;
            }

            await using var ms = new MemoryStream();
            image.Save(ms, PngBitmapEncoderOptions.Default);
            await _app.SendImageAsync(PeerId, ms.ToArray(), "image/png");
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't share the image: {ex.Message}";
        }
    }

    public async Task DeleteMessageAsync(ChatMessageViewModel message, DeleteMessageChoice choice)
    {
        if (choice is not (DeleteMessageChoice.ForMe or DeleteMessageChoice.ForEveryone)
            || !Messages.Contains(message))
            return;

        var forEveryone = choice == DeleteMessageChoice.ForEveryone;

        ActionError = null;
        try
        {
            await _app.DeleteMessageAsync(message.Id, PeerId, forPeer: forEveryone);
        }
        catch (Exception ex)
        {
            ActionError = forEveryone
                ? $"Couldn't delete for everyone: {ex.Message}"
                : $"Couldn't delete the message: {ex.Message}";
        }
    }

    public void ClearHistory(DeleteMessageChoice choice)
    {
        if (choice is not (DeleteMessageChoice.ForMe or DeleteMessageChoice.ForEveryone))
            return;

        ActionError = null;
        try
        {
            _app.ClearHistory(PeerId, forEveryone: choice == DeleteMessageChoice.ForEveryone);
            Messages.Clear();
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't clear the conversation: {ex.Message}";
        }
    }

    public void Detach()
    {
        _detached = true;
        _app.MessageAdded -= OnMessageAdded;
        _app.MessageSent -= OnMessageSent;
        _app.MessageDeleted -= OnMessageDeleted;
    }
}
