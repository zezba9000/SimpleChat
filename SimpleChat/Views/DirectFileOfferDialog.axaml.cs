using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SimpleChat.Services;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class DirectFileOfferDialog : Window
{
    private FilePickerSaveOptions _options = null!;
    private CancellationToken _token;
    internal Func<FilePickerSaveOptions, Task<IStorageFile?>> PickFile { private get; set; }

    public DirectFileOfferDialog()
    {
        InitializeComponent();
        // The native picker belongs to the offer window, not the main shell.
        PickFile = options => StorageProvider.SaveFilePickerAsync(options);
        Opened += (_, _) => Deny.Focus();
    }

    internal async Task<IStorageFile?> ShowOfferAsync(Window owner, DirectFileOffer offer, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        _token = ct;
        _options = AttachmentSave.FileOptions(offer.FileName, "Save incoming file");
        Sender.Text = $"{(string.IsNullOrWhiteSpace(offer.DisplayName) ? offer.PeerId : offer.DisplayName)} wants to send you:";
        FileName.Text = _options.SuggestedFileName;
        FileSize.Text = offer.FileSize == 1 ? "1 byte" : $"{offer.FileSize:N0} bytes";

        using var dismiss = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible) Close();
        }));
        return await ShowDialog<IStorageFile?>(owner);
    }

    private void OnDeny(object? sender, RoutedEventArgs e) => Close();

    private async void OnAccept(object? sender, RoutedEventArgs e)
    {
        if (!Accept.IsEnabled || _token.IsCancellationRequested)
            return;

        Accept.IsEnabled = false;
        PickerError.IsVisible = false;
        try
        {
            var file = await PickFile(_options);
            // Some platform pickers can still finish after their owner closes.
            if (_token.IsCancellationRequested || !IsVisible)
                file?.Dispose();
            else
                Close(file); // null (picker cancelled) declines the offer too.
        }
        catch (OperationCanceledException)
        {
            if (IsVisible) Close();
        }
        catch (Exception ex)
        {
            // A native picker may also fail during teardown; only a live offer
            // can still show an error and let its recipient retry or deny.
            if (!IsVisible || _token.IsCancellationRequested) return;
            PickerError.Text = $"Couldn’t open the save picker: {ex.Message}";
            PickerError.IsVisible = true;
            Accept.IsEnabled = true;
        }
    }
}
