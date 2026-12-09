using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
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

    public ChatSessionViewModel(ChatAppService app, KnownPeer peer, Func<Window?> getWindow)
    {
        _app = app;
        _getWindow = getWindow;
        Peer = peer;
        DisplayName = peer.DisplayName;
        PeerId = peer.PeerId;

        // Subscribe first: a peer may send immediately after reconnect. The
        // posted notification is deduplicated against this history snapshot.
        _app.MessageAdded += OnMessageAdded;
        _app.MessageDeleted += OnMessageDeleted;
        foreach (var message in _app.History.GetForPeer(peer.PeerId))
            Messages.Add(new ChatMessageViewModel(message));
        IsConnected = _app.Connections.GetConnection(peer.PeerId)?.IsConnected == true;
    }

    public KnownPeer Peer { get; }
    public string PeerId { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendTextCommand))]
    private string _composerText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionStatus))]
    [NotifyCanExecuteChangedFor(nameof(SendTextCommand), nameof(PasteImageCommand), nameof(AttachFileCommand))]
    private bool _isConnected;

    public string ConnectionStatus => IsConnected ? "Connected" : "Offline";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    private string? _actionError;

    public bool HasActionError => !string.IsNullOrEmpty(ActionError);

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

    public void SetConnected(bool connected) => IsConnected = connected;

    private void OnMessageAdded(object? sender, ChatMessage message)
    {
        if (message.PeerId != PeerId)
            return;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Messages.Any(m => m.Id == message.Id))
                return;
            Messages.Add(new ChatMessageViewModel(message));
        });
    }

    private void OnMessageDeleted(object? sender, string messageId)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var existing = Messages.FirstOrDefault(m => m.Id == messageId);
            if (existing is not null)
                Messages.Remove(existing);
        });
    }

    private bool CanShare() => IsConnected;
    private bool CanSendText() => CanShare() && !string.IsNullOrWhiteSpace(ComposerText);

    // The peer may have left after the UI enabled an action, e.g. while
    // the file picker or deletion dialog was open.
    private bool EnsureConnected(string offlineMessage)
    {
        if (IsConnected && _app.Connections.GetConnection(PeerId)?.IsConnected == true)
            return true;

        IsConnected = false;
        ActionError = offlineMessage;
        return false;
    }

    [RelayCommand(CanExecute = nameof(CanSendText))]
    private async Task SendTextAsync()
    {
        var draft = ComposerText;
        if (string.IsNullOrWhiteSpace(draft) || !EnsureConnected("Reconnect to send this message."))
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
            ActionError = $"Couldn't send the message: {ex.Message}";
        }
    }

    public async Task SendDroppedFileAsync(string path)
    {
        if (!EnsureConnected("Reconnect to share a file."))
            return;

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

    [RelayCommand(CanExecute = nameof(CanShare))]
    private async Task AttachFileAsync()
    {
        var window = _getWindow();
        if (window is null || !EnsureConnected("Reconnect to share a file."))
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

    [RelayCommand(CanExecute = nameof(CanShare))]
    private async Task PasteImageAsync()
    {
        var window = _getWindow();
        if (window?.Clipboard is null || !EnsureConnected("Reconnect to share an image."))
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
            if (EnsureConnected("Reconnect to share an image."))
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
        if (forEveryone && !EnsureConnected("Reconnect to delete this message for everyone."))
            return;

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

    [RelayCommand]
    private void ClearHistory()
    {
        ActionError = null;
        try
        {
            _app.ClearHistory(PeerId);
            Messages.Clear();
        }
        catch (Exception ex)
        {
            ActionError = $"Couldn't clear the conversation: {ex.Message}";
        }
    }

    public void Detach()
    {
        _app.MessageAdded -= OnMessageAdded;
        _app.MessageDeleted -= OnMessageDeleted;
    }
}
