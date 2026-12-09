using Avalonia.Platform.Storage;
using SimpleChat.Models;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

internal static class AttachmentSave
{
    internal static FilePickerSaveOptions PickerOptions(ChatMessage message)
    {
        var name = message.Type == ChatMessageType.Image
            ? ImageName(message.Body)
            : message.FileName ?? message.Body ?? message.FilePath;
        return FileOptions(name, "Save attachment as");
    }

    internal static FilePickerSaveOptions FileOptions(string? offeredName, string title)
    {
        var name = AttachmentName.PortableLeaf(offeredName);
        var extension = Path.GetExtension(name).TrimStart('.');
        return new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = name,
            DefaultExtension = extension is { Length: > 0 and <= 16 } && extension.All(char.IsAsciiLetterOrDigit)
                ? extension : null,
            ShowOverwritePrompt = true
        };
    }

    private static string ImageName(string? body)
    {
        if (body?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) != true)
            return "image.bin";
        var delimiter = body.IndexOf(';');
        if (delimiter is <= 5 or > 64)
            return "image.bin";

        return body[5..delimiter].ToLowerInvariant() switch
        {
            "image/png" => "image.png",
            "image/jpeg" or "image/jpg" => "image.jpg",
            "image/gif" => "image.gif",
            "image/webp" => "image.webp",
            "image/bmp" => "image.bmp",
            "image/tiff" => "image.tiff",
            "image/avif" => "image.avif",
            "image/heic" => "image.heic",
            "image/heif" => "image.heif",
            "image/x-icon" or "image/vnd.microsoft.icon" => "image.ico",
            _ => "image.bin"
        };
    }

    internal static Task WriteAsync(Func<Stream> openSource, IStorageFile destination, CancellationToken ct) => Task.Run(async () =>
    {
        // Share the same transactional Save As destination as a live transfer.
        // Close the source before committing in case two paths alias the same file.
        await using var save = DirectFileDestinationFactory.ForStorageFile(destination, leaveOpen: true);
        await using (var source = openSource())
        {
            if (source is FileStream file && file.Name == destination.TryGetLocalPath())
                return;
            await source.CopyToAsync(save.Stream, ct).ConfigureAwait(false);
        }
        await save.CommitAsync(ct).ConfigureAwait(false);
    }, ct);
}
