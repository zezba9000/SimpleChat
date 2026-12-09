using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class AttachmentUiTests
{
    [Fact]
    public async Task HistoryAndQueuedAttachmentsSaveLocallyAndImageOpensInResizableWindow()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory("SimpleChatAttachments-");
        var db = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db);
                var peer = new KnownPeer { PeerId = "media", DisplayName = "Morgan" };
                app.Peers.Upsert(peer);
                // GIF is intentionally not the PNG encoding used by bitmap.Save.
                var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
                var receivedFile = Path.Combine(dir.FullName, "files", "received.txt");
                await File.WriteAllTextAsync(receivedFile, "received file", ct);
                app.History.Insert(new ChatMessage
                {
                    Id = "received-file", PeerId = peer.PeerId, Type = ChatMessageType.File,
                    Direction = MessageDirection.Inbound, FileName = "notes.txt", FilePath = receivedFile
                });
                app.History.Insert(new ChatMessage
                {
                    Id = "received-image", PeerId = peer.PeerId, Type = ChatMessageType.Image,
                    Direction = MessageDirection.Inbound, Body = $"data:image/gif;base64,{Convert.ToBase64String(gif)}"
                });
                await app.SendTextAsync(peer.PeerId, "text has no save action");
                await app.SendImageAsync(peer.PeerId, gif, "image/gif");
                var outgoing = Path.Combine(dir.FullName, "original.bin");
                byte[] original = [9, 0, 7];
                await File.WriteAllBytesAsync(outgoing, original, ct);
                await app.SendFileAsync(peer.PeerId, outgoing, ct);
                await File.WriteAllBytesAsync(outgoing, [4, 5], ct);
                var legacyFile = Path.Combine(dir.FullName, "legacy.bin");
                await File.WriteAllBytesAsync(legacyFile, original, ct);
                app.History.Insert(new ChatMessage
                {
                    Id = Guid.NewGuid().ToString("N"), PeerId = peer.PeerId, Type = ChatMessageType.File,
                    Direction = MessageDirection.Outbound, FileName = "legacy.bin", FilePath = legacyFile
                });

                var window = new Window { Width = 850, Height = 800 };
                var chat = new ChatSessionViewModel(app, peer, () => window);
                window.Content = new ChatView { DataContext = chat };
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    var buttons = window.GetVisualDescendants().OfType<Button>().ToList();
                    Assert.False(chat.IsConnected);
                    foreach (var online in new[] { false, true })
                    {
                        chat.SetConnected(online);
                        Dispatcher.UIThread.RunJobs();
                        var save = buttons.Where(b => Equals(b.Content, "Save as…") && b.IsEffectivelyVisible).ToArray();
                        Assert.Equal(5, save.Length);
                        foreach (var button in save)
                        {
                            Assert.True(button.IsEffectivelyEnabled);
                            var message = Assert.IsType<ChatMessageViewModel>(button.DataContext);
                            // Choosing the backing path must work for received files as well as for a sender
                            // whose original file changed since the queued snapshot was made.
                            var target = message.IsImage ? Path.Combine(dir.FullName, message.Id + ".gif")
                                : message.IsPending ? outgoing : message.FilePath!;
                            if (message.IsImage)
                                await File.WriteAllBytesAsync(target, new byte[256], ct);
                            await chat.SaveAttachmentAsAsync(message, async options =>
                            {
                                Assert.Equal(message.IsImage ? "image.gif" : message.FileName, options.SuggestedFileName);
                                return await window.StorageProvider.TryGetFileFromPathAsync(target);
                            }, ct);
                            Assert.Null(chat.ActionError);
                            if (message.IsImage || message.IsOutbound)
                                Assert.Equal(message.IsImage ? gif : original, await File.ReadAllBytesAsync(target, ct));
                            else
                                Assert.Equal("received file", await File.ReadAllTextAsync(target, ct));
                        }
                    }

                    var open = buttons.First(b => AutomationProperties.GetName(b) == "Open shared image" && b.IsEffectivelyVisible);
                    open.BringIntoView();
                    window.UpdateLayout();
                    var point = open.TranslatePoint(new Point(open.Bounds.Width / 2, open.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                    Dispatcher.UIThread.RunJobs();
                    var viewer = Assert.IsType<ImageViewerWindow>(Assert.Single(window.OwnedWindows));
                    var image = Assert.IsType<Image>(viewer.Content);
                    Assert.Same(((ChatMessageViewModel)open.DataContext!).Image, image.Source);
                    Assert.Equal(Stretch.Uniform, image.Stretch);
                    Assert.True(viewer.CanResize && viewer.CanMaximize);
                    viewer.WindowState = WindowState.Maximized;
                    Assert.Equal(WindowState.Maximized, viewer.WindowState);
                    Assert.True(window.IsEnabled);
                    viewer.Close();
                    Assert.Empty(window.OwnedWindows);

                    var file = chat.Messages.Single(m => !m.IsOutbound && m.IsFile);
                    File.Delete(receivedFile);
                    await chat.SaveAttachmentAsAsync(file, _ => Task.FromResult<IStorageFile?>(null), ct);
                    Assert.Null(chat.ActionError); // Cancel does not attempt to open a missing attachment.
                    await chat.SaveAttachmentAsAsync(file, _ => window.StorageProvider.TryGetFileFromPathAsync(outgoing), ct);
                    Assert.Contains("Couldn't save", chat.ActionError);
                    Assert.Equal(original, await File.ReadAllBytesAsync(outgoing, ct));
                }
                finally
                {
                    window.Close();
                    chat.Detach();
                }
                return true;
            }, ct);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={db}");
            SqliteConnection.ClearPool(pool);
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedCopyReleasesSourceAndLeavesPreviousDestinationIntact(bool cancel)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dir = Directory.CreateTempSubdirectory("SimpleChatSave-");
        var path = Path.Combine(dir.FullName, "existing.txt");
        try
        {
            await File.WriteAllTextAsync(path, "keep this file", timeout.Token);
            await session.Dispatch(async () =>
            {
                var window = new Window();
                try
                {
                    using var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                    Assert.NotNull(file);
                    using var stop = new CancellationTokenSource();
                    var source = new InterruptedSource(cancel ? stop : null);
                    var copy = AttachmentSave.WriteAsync(() => source, file, stop.Token);
                    if (cancel)
                        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copy);
                    else
                        await Assert.ThrowsAsync<IOException>(() => copy);
                    Assert.False(source.CanRead);
                    return true;
                }
                finally { window.Close(); }
            }, timeout.Token);
            Assert.Equal("keep this file", await File.ReadAllTextAsync(path, timeout.Token));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    private sealed class InterruptedSource(CancellationTokenSource? stop) : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync("partial"u8.ToArray(), cancellationToken);
            stop?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Source failed during read.");
        }
    }

    [Theory]
    [InlineData(@"..\..\folder/sales.txt", "sales.txt", "txt")]
    [InlineData(@"C:\reports\CON.txt", "_CON.txt", "txt")]
    [InlineData("LPT2", "_LPT2", null)]
    [InlineData("../bad:\"name?\u202e.txt. ", "bad__name__.txt", "txt")]
    [InlineData("../..", "attachment", null)]
    public void FileSuggestionIsAPortableLeaf(string input, string name, string? extension)
    {
        var options = AttachmentSave.PickerOptions(new ChatMessage
            { Id = "id", PeerId = "peer", Type = ChatMessageType.File, FileName = input });
        Assert.Equal(name, options.SuggestedFileName);
        Assert.Equal(extension, options.DefaultExtension);
    }

    [Theory]
    [InlineData("data:image/JPEG;base64,...", "image.jpg")]
    [InlineData("data:image/png;base64,...", "image.png")]
    [InlineData("data:image/../../unsafe.exe;base64,...", "image.bin")]
    [InlineData(null, "image.bin")]
    public void ImageSuggestionUsesKnownMediaTypeOnly(string? body, string name)
    {
        var options = AttachmentSave.PickerOptions(new ChatMessage
            { Id = "../id", PeerId = "peer", Type = ChatMessageType.Image, Body = body });
        Assert.Equal(name, options.SuggestedFileName);
    }
}
