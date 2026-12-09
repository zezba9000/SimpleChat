using System.Globalization;
using System.Text;
using Avalonia.Platform.Storage;
using SimpleChat.Models;

namespace SimpleChat.ViewModels;

internal static class AttachmentSave
{
    internal static FilePickerSaveOptions PickerOptions(ChatMessage message)
    {
        var name = message.Type == ChatMessageType.Image
            ? ImageName(message.Body)
            : SafeFileName(message.FileName ?? message.Body ?? message.FilePath);
        var extension = Path.GetExtension(name).TrimStart('.');
        return new FilePickerSaveOptions
        {
            Title = "Save attachment as",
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

    private static string SafeFileName(string? name)
    {
        // A Linux peer can send Windows paths and vice versa. Apply portable
        // filename rules, including when reading pre-existing history.
        var leaf = Path.GetFileName(name?.Replace('\\', '/')) ?? "";
        var safe = string.Concat(leaf.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format
            || "<>:\"|?*".Contains(c) ? '_' : c)).Trim().Trim(' ', '.');
        if (safe.Length == 0)
            return "attachment";

        var stem = safe.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem is ['C', 'O', 'M', _] or ['L', 'P', 'T', _] && "0123456789¹²³".Contains(stem[3])))
            safe = "_" + safe;

        if (Encoding.UTF8.GetByteCount(safe) <= 255)
            return safe;
        var extension = Path.GetExtension(safe);
        return extension.Length <= 17 ? "attachment" + extension : "attachment";
    }

    internal static async Task WriteAsync(Func<Stream> openSource, IStorageFile destination, CancellationToken ct)
    {
        // Copy to a sibling first. A legacy attachment can be the destination
        // itself (even via another path), and the source can fail mid-read.
        var path = destination.TryGetLocalPath();
        string? temp = null;
        var sibling = false;
        try
        {
            await Task.Run(async () =>
            {
                await using var source = openSource();
                // Compare the actual opened file, not the original send path:
                // a retained snapshot may differ from that path's current contents.
                if (path is not null && source is FileStream file && file.Name == path)
                    return;

                FileStream? localStage = null;
                if (path is not null)
                {
                    // Sandboxed pickers may grant access to the chosen file only.
                    try { localStage = CreateStagingFile(Path.GetDirectoryName(path)!); }
                    catch (UnauthorizedAccessException) { }
                }
                sibling = localStage is not null;
                await using var staging = localStage ?? CreateStagingFile(Path.GetTempPath());
                temp = staging.Name;
                await source.CopyToAsync(staging, ct).ConfigureAwait(false);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (temp is null)
                return;
            if (sibling)
            {
                File.Move(temp, path!, overwrite: true);
                temp = null;
                return;
            }

            // Virtual storage has no atomic rename-by-path. The complete
            // snapshot is ready and the source is closed before opening it.
            await using var snapshot = File.OpenRead(temp);
            await using var output = await destination.OpenWriteAsync();
            if (output.CanSeek)
            {
                output.Position = 0;
                output.SetLength(0);
            }
            await snapshot.CopyToAsync(output);
        }
        finally
        {
            if (temp is not null)
                File.Delete(temp);
        }
    }

    private static FileStream CreateStagingFile(string directory)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(directory, $".simplechat-{Guid.NewGuid():N}.tmp"), options);
    }
}
