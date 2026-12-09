using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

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

        foreach (var message in _app.History.GetForPeer(peer.PeerId))
            Messages.Add(new ChatMessageViewModel(message));

        _app.MessageAdded += OnMessageAdded;
        _app.MessageDeleted += OnMessageDeleted;
        IsConnected = _app.Connections.GetConnection(peer.PeerId)?.IsConnected == true;
    }

    public KnownPeer Peer { get; }
    public string PeerId { get; }

    [ObservableProperty]
    private string _displayName;

    [ObservableProperty]
    private string _composerText = string.Empty;

    [ObservableProperty]
    private bool _isConnected;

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

    [RelayCommand]
    private async Task SendTextAsync()
    {
        var text = ComposerText.Trim();
        if (string.IsNullOrEmpty(text))
            return;
        ComposerText = string.Empty;
        await _app.SendTextAsync(PeerId, text);
    }

    public Task SendDroppedFileAsync(string path) => _app.SendFileAsync(PeerId, path);

    [RelayCommand]
    private async Task AttachFileAsync()
    {
        var window = _getWindow();
        if (window is null)
            return;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Share a file",
            AllowMultiple = false
        });

        var file = files.FirstOrDefault();
        if (file is null)
            return;

        var path = file.TryGetLocalPath();
        if (path is null)
            return;

        await _app.SendFileAsync(PeerId, path);
    }

    [RelayCommand]
    private async Task PasteImageAsync()
    {
        var window = _getWindow();
        if (window?.Clipboard is null)
            return;

        try
        {
            using var image = await window.Clipboard.TryGetBitmapAsync();
            if (image is null)
                return;

            await using var ms = new MemoryStream();
            image.Save(ms);
            await _app.SendImageAsync(PeerId, ms.ToArray(), "image/png");
        }
        catch
        {
            // Clipboard may not contain an image
        }
    }

    [RelayCommand]
    private async Task DeleteLocalAsync(ChatMessageViewModel? message)
    {
        if (message is null)
            return;
        await _app.DeleteMessageAsync(message.Id, PeerId, forPeer: false);
    }

    [RelayCommand]
    private async Task DeleteForPeerAsync(ChatMessageViewModel? message)
    {
        if (message is null)
            return;
        await _app.DeleteMessageAsync(message.Id, PeerId, forPeer: true);
    }

    [RelayCommand]
    private void ClearHistory()
    {
        _app.ClearHistory(PeerId);
        Messages.Clear();
    }

    public void Detach()
    {
        _app.MessageAdded -= OnMessageAdded;
        _app.MessageDeleted -= OnMessageDeleted;
    }
}
