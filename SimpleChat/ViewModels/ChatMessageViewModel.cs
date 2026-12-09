using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;

namespace SimpleChat.ViewModels;

public partial class ChatMessageViewModel : ViewModelBase
{
    private const int CollapseThreshold = 400;
    private string _senderName;

    public ChatMessageViewModel(ChatMessage message) : this(message, message.PeerId) { }

    internal ChatMessageViewModel(ChatMessage message, string peerName)
    {
        Message = message;
        _senderName = IsOutbound ? "You" : peerName;
        IsLongText = message.Type == ChatMessageType.Text
                     && message.Body is not null
                     && message.Body.Length > CollapseThreshold;
        IsExpanded = !IsLongText;
        Image = TryLoadImage(message);
    }

    public ChatMessage Message { get; }
    public string Id => Message.Id;
    public string SenderName => _senderName;
    public bool IsOutbound => Message.Direction == MessageDirection.Outbound;
    public bool IsText => Message.Type == ChatMessageType.Text;
    public bool IsImage => Message.Type == ChatMessageType.Image;
    public bool IsFile => Message.Type == ChatMessageType.File;
    public bool IsAttachment => IsImage || IsFile;
    public string? Text => Message.Body;
    public string? FileName => Message.FileName ?? Message.Body;
    public string? FilePath => Message.FilePath;
    public string Timestamp => Message.CreatedUtc.ToLocalTime().ToString("g");
    public bool IsPending => Message.IsPending;
    public string DeleteActionLabel => $"Delete {(IsPending ? "queued" : IsOutbound ? "sent" : "received")} message from {Timestamp}";
    public bool IsLongText { get; }
    public Bitmap? Image { get; }
    public bool HasImagePreview => Image is not null;

    internal void UpdatePeerName(string name)
    {
        if (!IsOutbound) SetProperty(ref _senderName, name, nameof(SenderName));
    }

    internal void MarkSent()
    {
        Message.IsPending = false;
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(DeleteActionLabel));
    }

    private static Bitmap? TryLoadImage(ChatMessage message)
    {
        if (message.Type != ChatMessageType.Image || message.Body is null)
            return null;

        try
        {
            const string marker = ";base64,";
            var idx = message.Body.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return null;
            var bytes = Convert.FromBase64String(message.Body[(idx + marker.Length)..]);
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewText), nameof(ExpandLabel))]
    private bool _isExpanded;

    public string PreviewText
    {
        get
        {
            if (Text is null)
                return string.Empty;
            if (IsExpanded || !IsLongText)
                return Text;
            return Text[..CollapseThreshold] + "…";
        }
    }

    public string ExpandLabel => IsExpanded ? "Show less" : "Show more";

    [RelayCommand]
    private void ToggleExpand() => IsExpanded = !IsExpanded;
}
