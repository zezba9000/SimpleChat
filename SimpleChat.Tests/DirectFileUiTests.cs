using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class DirectFileUiTests
{
    [Fact]
    public Task SendFileRequiresCapableOnlinePeerAndReportsOutcomeWithoutAddingAMessage() =>
        InWindow(async (app, shell, window, directory, ct) =>
        {
            var chat = Assert.IsType<ChatSessionViewModel>(shell.CurrentPage);
            var direct = Button(window, "Send File");
            var attach = Button(window, "Attach file");
            Assert.False(direct.IsEffectivelyEnabled);
            Assert.True(attach.IsEffectivelyEnabled);
            var withoutDirectFiles = await ConnectAsync(app, chat.PeerId, false, ct);
            using (withoutDirectFiles.Client)
            {
                await Until(() => chat.IsConnected, ct);
                Assert.False(direct.IsEffectivelyEnabled);
            }
            await Until(() => !chat.IsConnected, ct);

            var remote = await ConnectAsync(app, chat.PeerId, true, ct);
            using var client = remote.Client;
            var stream = client.GetStream();
            await Until(() => direct.IsEffectivelyEnabled, ct);
            var source = Path.Combine(directory, "notes.txt");
            await File.WriteAllTextAsync(source, "hello", ct);
            async Task<IReadOnlyList<IStorageFile>> Pick(FilePickerOpenOptions options)
            {
                Assert.False(options.AllowMultiple);
                return [(await window.StorageProvider.TryGetFileFromPathAsync(source))!];
            }
            await chat.PickAndSendDirectFileAsync(_ => Task.FromResult<IReadOnlyList<IStorageFile>>([]));

            var transfer = chat.PickAndSendDirectFileAsync(Pick);
            var offer = Assert.IsType<DirectFileOfferMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            Assert.Equal("notes.txt", offer.FileName);
            Assert.Contains("Waiting for Morgan", shell.DirectFileStatus);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileResultMessage { TransferId = offer.TransferId, Committed = false }, remote.Cipher, ct);
            await transfer;
            Assert.Contains("declined notes.txt", shell.DirectFileStatus);

            transfer = chat.PickAndSendDirectFileAsync(Pick);
            offer = Assert.IsType<DirectFileOfferMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            await MessageFramer.WriteFrameAsync(stream, new DirectFileReadyMessage { TransferId = offer.TransferId, Offset = 0 }, remote.Cipher, ct);
            var chunk = Assert.IsType<DirectFileChunkMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            Assert.Equal("hello"u8.ToArray(), chunk.Data);
            await Until(() => shell.DirectFileStatus == "Sending notes.txt to Morgan…", ct);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileReadyMessage { TransferId = offer.TransferId, Offset = chunk.Data.Length }, remote.Cipher, ct);
            Assert.IsType<DirectFileEndMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            await MessageFramer.WriteFrameAsync(stream, new DirectFileResultMessage { TransferId = offer.TransferId, Committed = true }, remote.Cipher, ct);
            await transfer;
            Assert.Contains("Transfer complete", shell.DirectFileStatus);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                label => label.IsEffectivelyVisible && label.Text == shell.DirectFileStatus);

            transfer = chat.PickAndSendDirectFileAsync(Pick);
            offer = Assert.IsType<DirectFileOfferMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            await MessageFramer.WriteFrameAsync(stream, new DirectFileReadyMessage { TransferId = offer.TransferId, Offset = 0 }, remote.Cipher, ct);
            Assert.IsType<DirectFileChunkMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            await MessageFramer.WriteFrameAsync(stream, new DirectFileResultMessage { TransferId = offer.TransferId, Committed = false }, remote.Cipher, ct);
            await transfer;
            Assert.Contains("Transfer failed", shell.DirectFileStatus);

            await chat.PickAndSendDirectFileAsync(_ => throw new IOException("Picker unavailable"));
            Assert.Contains("Picker unavailable", shell.DirectFileStatus);
            var stalePicker = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var picking = chat.PickAndSendDirectFileAsync(_ => stalePicker.Task);
            client.Close();
            await Until(() => !direct.IsEffectivelyEnabled, ct);
            await picking.WaitAsync(ct);
            Assert.Contains("disconnected", shell.DirectFileStatus);
            stalePicker.SetResult(await Pick(new FilePickerOpenOptions()));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(attach.IsEffectivelyEnabled);
            Assert.Empty(chat.Messages);
            Assert.Empty(app.History.GetForPeer(chat.PeerId));
        });

    [Fact]
    public Task OfferPromptsOnOtherPagesAndClosesOnDenialPickerCancellationOrDisconnect() =>
        InWindow(async (app, shell, window, directory, ct) =>
        {
            var peer = Assert.Single(shell.Peers);
            var remote = await ConnectAsync(app, peer.Peer.PeerId, true, ct);
            using var client = remote.Client;
            var stream = client.GetStream();
            await Until(() => peer.IsOnline, ct);
            async Task<DirectFileOfferDialog> Offer(long id)
            {
                await MessageFramer.WriteFrameAsync(stream, new DirectFileOfferMessage
                    { TransferId = id, FileName = "notes.txt", FileSize = 42 }, remote.Cipher, ct);
                await Until(() => window.OwnedWindows.Count > 0, ct);
                var dialog = Assert.IsType<DirectFileOfferDialog>(Assert.Single(window.OwnedWindows));
                var labels = dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                Assert.Contains(labels, t => t?.Contains("Morgan") == true);
                Assert.Contains("notes.txt", labels);
                Assert.Contains("42 bytes", labels);
                return dialog;
            }
            async Task AssertDeclined(long id)
            {
                var result = Assert.IsType<DirectFileResultMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
                Assert.Equal(id, result.TransferId);
                Assert.False(result.Committed);
                Assert.Empty(window.OwnedWindows);
            }

            shell.ShowSettingsCommand.Execute(null);
            var dialog = await Offer(1);
            var pickerCalls = 0;
            dialog.PickFile = _ => { pickerCalls++; return Task.FromResult<IStorageFile?>(null); };
            Click(dialog, "Deny");
            await AssertDeclined(1);
            Assert.Equal(0, pickerCalls);
            Assert.Same(shell.Settings, shell.CurrentPage);

            var other = new KnownPeer { PeerId = "other", DisplayName = "Other conversation" };
            app.Peers.Upsert(other);
            shell.Peers.Add(new PeerListItemViewModel(other));
            shell.SelectedPeer = shell.Peers.Last();
            dialog = await Offer(2);
            dialog.PickFile = options =>
            {
                pickerCalls++;
                Assert.Equal("notes.txt", options.SuggestedFileName);
                return Task.FromResult<IStorageFile?>(null);
            };
            Click(dialog, "Accept");
            await AssertDeclined(2);
            Assert.Equal(1, pickerCalls);

            dialog = await Offer(3);
            var existing = Path.Combine(directory, "selected.txt");
            await File.WriteAllTextAsync(existing, "old contents", ct);
            dialog.PickFile = _ => window.StorageProvider.TryGetFileFromPathAsync(existing);
            Click(dialog, "Accept");
            var ready = Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            Assert.Equal(0, ready.Offset);
            var bytes = new byte[42];
            await MessageFramer.WriteFrameAsync(stream, new DirectFileChunkMessage { TransferId = 3, Offset = 0, Data = bytes }, remote.Cipher, ct);
            ready = Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            Assert.Equal(42, ready.Offset);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileEndMessage { TransferId = 3 }, remote.Cipher, ct);
            var result = Assert.IsType<DirectFileResultMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            Assert.True(result.Committed);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(existing, ct));

            dialog = await Offer(4);
            dialog.PickFile = _ => throw new InvalidOperationException("The picker must not open for a withdrawn offer.");
            await MessageFramer.WriteFrameAsync(stream, new DirectFileCancelMessage { TransferId = 4 }, remote.Cipher, ct);
            await AssertDeclined(4);

            dialog = await Offer(5);
            var picker = new TaskCompletionSource<IStorageFile?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.PickFile = _ => picker.Task;
            Click(dialog, "Accept");
            client.Close();
            await Until(() => window.OwnedWindows.Count == 0, ct);
            // A native picker may finish late. Its choice must never become a destination.
            await File.WriteAllTextAsync(existing, "preserve", ct);
            picker.SetResult(await window.StorageProvider.TryGetFileFromPathAsync(existing));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("preserve", await File.ReadAllTextAsync(existing, ct));
            Assert.Empty(Directory.GetFiles(directory, ".simplechat-*.part"));
            Assert.Equal("other", Assert.IsType<ChatSessionViewModel>(shell.CurrentPage).PeerId);
            Assert.Empty(app.History.GetForPeer(peer.Peer.PeerId));
        });

    [Fact]
    public async Task NotificationsOnlyForNewInboundItemsAndFilePromptSurvivesUnavailableAudio()
    {
        var played = new ConcurrentQueue<NotificationCue>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task PlayAsync(NotificationCue cue, CancellationToken ct)
        {
            played.Enqueue(cue);
            if (cue == NotificationCue.FileRequest)
            {
                await release.Task.WaitAsync(ct);
                throw new IOException("No audio device");
            }
        }
        await InWindow(async (app, shell, window, _, ct) =>
        {
            var peer = Assert.Single(shell.Peers);
            var remote = await ConnectAsync(app, peer.Peer.PeerId, true, ct, receipts: true);
            using var client = remote.Client;
            var stream = client.GetStream();
            Task Write(ProtocolMessage frame) => MessageFramer.WriteFrameAsync(stream, frame, remote.Cipher, ct);
            async Task Ack(string id) => Assert.Equal(id,
                Assert.IsType<MessageReceipt>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct)).MessageId);
            await Until(() => peer.IsOnline, ct);
            shell.ShowSettingsCommand.Execute(null);

            await app.SendTextAsync(peer.Peer.PeerId, "from me");
            var outbound = Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct));
            await Write(new MessageReceipt { MessageId = outbound.MessageId });
            await Until(() => app.History.GetMessage(outbound.MessageId, peer.Peer.PeerId) is { IsPending: false }, ct);
            Assert.Empty(played);

            var text = new TextMessage { MessageId = "text", Text = "hello" };
            var image = new ImageMessage { MessageId = "image", MimeType = "image/png", DataBase64 = "AQ==" };
            for (var i = 0; i < 2; i++)
            {
                await Write(text);
                await Ack("text");
                await Write(image);
                await Ack("image");
                var transfer = $"transfer-{i}";
                await Write(new FileStartMessage { TransferId = transfer, MessageId = "file", FileName = "a.bin", FileSize = 1 });
                await Write(new FileChunkMessage { TransferId = transfer, Sequence = 0, DataBase64 = "AQ==" });
                await Write(new FileEndMessage { TransferId = transfer });
                await Ack("file");
            }
            await Until(() => played.Count >= 3, ct);
            shell.SelectedPeer = peer; // Reload the four history rows, without replaying their sounds.
            Assert.Equal(4, Assert.IsType<ChatSessionViewModel>(shell.CurrentPage).Messages.Count);

            await Write(new DirectFileOfferMessage { TransferId = 1, FileName = "one-time.txt", FileSize = 0 });
            await Until(() => window.OwnedWindows.Count == 1 && played.Contains(NotificationCue.FileRequest), ct);
            Click(Assert.IsType<DirectFileOfferDialog>(Assert.Single(window.OwnedWindows)), "Deny");
            Assert.False(Assert.IsType<DirectFileResultMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct)).Committed);
            // The prompt and its reply were usable before audio even finished initializing.
            release.SetResult();
            await Write(new TextMessage { MessageId = "last", Text = "still online" });
            await Ack("last");
            await Until(() => played.Count >= 5, ct);
            Assert.Equal(new[] { NotificationCue.Message, NotificationCue.Message, NotificationCue.Message,
                NotificationCue.FileRequest, NotificationCue.Message }, played);
        }, PlayAsync);
    }

    [Fact]
    public Task AcceptAndChooseDestinationSavesOnlyAfterCompleteTransfer() =>
        InWindow(async (app, shell, window, directory, ct) =>
        {
            var peer = Assert.Single(shell.Peers);
            var remote = await ConnectAsync(app, peer.Peer.PeerId, true, ct);
            using var client = remote.Client;
            var stream = client.GetStream();
            var output = Path.Combine(directory, "my-copy.bin");
            await File.WriteAllTextAsync(output, "previous contents", ct);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileOfferMessage
                { TransferId = 1, FileName = "shared.bin", FileSize = 3 }, remote.Cipher, ct);
            await Until(() => window.OwnedWindows.Count == 1, ct);
            var dialog = Assert.IsType<DirectFileOfferDialog>(Assert.Single(window.OwnedWindows));
            dialog.PickFile = _ => window.StorageProvider.TryGetFileFromPathAsync(output);
            Click(dialog, "Accept");
            Assert.Equal(0L, Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct)).Offset);
            await MessageFramer.WriteFrameAsync(stream, new DirectFileChunkMessage
                { TransferId = 1, Offset = 0, Data = [3, 5, 7] }, remote.Cipher, ct);
            Assert.Equal(3L, Assert.IsType<DirectFileReadyMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct)).Offset);
            Assert.Equal("previous contents", await File.ReadAllTextAsync(output, ct));
            await MessageFramer.WriteFrameAsync(stream, new DirectFileEndMessage { TransferId = 1 }, remote.Cipher, ct);
            Assert.True(Assert.IsType<DirectFileResultMessage>(await MessageFramer.ReadFrameAsync(stream, remote.Cipher, ct)).Committed);
            await Until(() => shell.StatusText.Contains("Saved shared.bin"), ct);
            Assert.Equal(new byte[] { 3, 5, 7 }, await File.ReadAllBytesAsync(output, ct));
            Assert.Empty(app.History.GetForPeer(peer.Peer.PeerId));
        });

    private static async Task<(TcpClient Client, AesCipher Cipher)> ConnectAsync(ChatAppService app, string id, bool capable,
        CancellationToken ct, bool receipts = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connection = app.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct));
        var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
        await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
        {
            PeerId = id, DisplayName = "Morgan", AppVersion = AppRelease.Version,
            SupportsDirectFiles = capable, SupportsReceipts = receipts
        }, cipher, ct);
        await connection;
        return (client, cipher);
    }

    private static Button Button(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(name, b.Content));

    private static void Click(Window window, string name)
    {
        window.UpdateLayout();
        var button = Button(window, name);
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(10, ct);
    }

    private static async Task InWindow(Func<ChatAppService, MainWindowViewModel, MainWindow, string, CancellationToken, Task> test,
        Func<NotificationCue, CancellationToken, Task>? playSound = null)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var directory = Directory.CreateTempSubdirectory("SimpleChatDirectUI-");
        var db = Path.Combine(directory.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, false, false, null, new HeadlessVoicePlatform());
                app.Peers.Upsert(new KnownPeer { PeerId = "morgan", DisplayName = "Morgan" });
                var shell = new MainWindowViewModel(app, playSound ?? ((_, _) => Task.CompletedTask));
                var window = new MainWindow { DataContext = shell };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    await test(app, shell, window, directory.FullName, timeout.Token);
                }
                finally { window.Close(); }
                return true;
            }, timeout.Token);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={db}");
            SqliteConnection.ClearPool(pool);
            directory.Delete(true);
        }
    }
}
