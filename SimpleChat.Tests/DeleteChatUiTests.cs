using System.Net;
using System.Net.Sockets;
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
public class DeleteChatUiTests
{
    [Fact]
    public Task OfflineDeletePreservesChatOnCancelOrFailureThenSelectsRemainingPeer() =>
        InWindow(withOtherPeer: true, async (app, shell, window, db, ct) =>
        {
            var chat = Assert.IsType<ChatSessionViewModel>(shell.CurrentPage);
            Assert.False(chat.IsConnected);
            await app.SendTextAsync(chat.PeerId, "queued for Morgan");
            await app.SendTextAsync("riley", "keep this");
            Dispatcher.UIThread.RunJobs();
            var queued = Assert.Single(chat.Messages);
            Assert.True(queued.IsPending);
            chat.ComposerText = "draft";
            var item = shell.SelectedPeer;
            var status = shell.StatusText;

            var dialog = OpenConfirmation(window);
            var copy = string.Join(" ", dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Contains("Delete your chat with Morgan?", copy);
            Assert.Contains("Peer ID: morgan", copy);
            Assert.Contains("this device", copy);
            Assert.Contains("queued sends", copy);
            Assert.Contains("forgets the connection", copy);
            Assert.Contains("other person’s history", copy);
            Assert.True(Button(dialog, "Cancel").IsFocused);

            foreach (var key in new[] { PhysicalKey.Enter, PhysicalKey.Escape })
            {
                dialog.KeyPressQwerty(key, RawInputModifiers.None);
                window.KeyReleaseQwerty(key, RawInputModifiers.None);
                await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
                dialog = OpenConfirmation(window);
            }
            dialog.Close(); // Closing via the title bar must not confirm.
            await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
            Assert.Equal(status, shell.StatusText);
            Assert.Same(chat, shell.CurrentPage);
            Assert.Equal("draft", chat.ComposerText);
            Assert.Single(app.History.GetForPeer(chat.PeerId));

            // A failed commit must not remove the sidebar row or tear down the session.
            using var storage = new SqliteConnection($"Data Source={db}");
            storage.Open();
            using var trigger = storage.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER reject_forget BEFORE DELETE ON known_peers
                BEGIN SELECT RAISE(ABORT, 'test storage failure'); END
                """;
            trigger.ExecuteNonQuery();
            Activate(OpenConfirmation(window), "Delete chat");
            await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
            Assert.Contains("test storage failure", chat.ActionError);
            Assert.Same(item, shell.SelectedPeer);
            Assert.Same(chat, shell.CurrentPage);
            Assert.Equal(2, shell.Peers.Count);
            Assert.True(Assert.Single(app.History.GetForPeer(chat.PeerId)).IsPending);
            Assert.Equal("draft", chat.ComposerText);
            trigger.CommandText = "DROP TRIGGER reject_forget";
            trigger.ExecuteNonQuery();

            Activate(OpenConfirmation(window), "Delete chat");
            await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
            Dispatcher.UIThread.RunJobs();
            var next = Assert.Single(shell.Peers);
            Assert.Same(next, shell.SelectedPeer);
            Assert.Same(next, window.GetVisualDescendants().OfType<ListBox>().Single().SelectedItem);
            var remaining = Assert.IsType<ChatSessionViewModel>(shell.CurrentPage);
            Assert.Equal("riley", remaining.PeerId);
            Assert.Equal("keep this", Assert.Single(remaining.Messages).Text);
            Assert.False(app.Peers.IsKnown(chat.PeerId));
            Assert.Empty(app.History.GetForPeer(chat.PeerId));
        });

    [Fact]
    public Task OnlineDeleteDisconnectsLastPeerAndClearsItsTransferStatus() =>
        InWindow(withOtherPeer: false, async (app, shell, window, _, ct) =>
        {
            var chat = Assert.IsType<ChatSessionViewModel>(shell.CurrentPage);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            async Task<TcpClient> ConnectAsync()
            {
                var connect = app.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct);
                var client = await listener.AcceptTcpClientAsync(ct);
                var stream = client.GetStream();
                var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct));
                var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
                await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
                {
                    PeerId = chat.PeerId, DisplayName = chat.DisplayName,
                    AppVersion = AppRelease.Version, SupportsDirectFiles = true
                }, cipher, ct);
                await connect;
                return client;
            }
            using var remote = await ConnectAsync();
            while (!chat.IsConnected) await Task.Delay(10, ct);

            Activate(OpenConfirmation(window), "Cancel");
            await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
            Assert.Same(chat, shell.CurrentPage);
            Assert.True(app.Connections.GetConnection(chat.PeerId)?.IsConnected);
            await chat.PickAndSendDirectFileAsync(_ => throw new IOException("Picker unavailable"));
            Assert.Contains("Picker unavailable", shell.DirectFileStatus);
            var picker = new TaskCompletionSource<IReadOnlyList<IStorageFile>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = chat.PickAndSendDirectFileAsync(_ => picker.Task);

            Activate(OpenConfirmation(window), "Delete chat");
            await shell.DeleteChatCommand.ExecutionTask!.WaitAsync(ct);
            await pending.WaitAsync(ct);
            picker.SetResult([]);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Null(app.Connections.GetConnection(chat.PeerId));
            Assert.Empty(shell.Peers);
            Assert.Null(shell.SelectedPeer);
            Assert.Same(shell.Settings, shell.CurrentPage);
            Assert.True(shell.NoPeers);
            Assert.Null(shell.DirectFileStatus);
            Assert.Contains("Deleted chat with Morgan", shell.StatusText);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                t => t.IsEffectivelyVisible && t.Text == "Connect with a peer to start your first chat.");

            // Explicitly starting a new chat with the same peer must not
            // reactivate the old session's message subscriptions.
            using var newRemote = await ConnectAsync();
            while (shell.CurrentPage is not ChatSessionViewModel { IsConnected: true })
                await Task.Delay(10, ct);
            var reopened = Assert.IsType<ChatSessionViewModel>(shell.CurrentPage);
            Assert.NotSame(chat, reopened);
            await app.SendTextAsync(chat.PeerId, "new conversation");
            while (reopened.Messages.Count == 0) await Task.Delay(10, ct);
            Assert.Empty(chat.Messages);
        });

    private static DeleteChatDialog OpenConfirmation(Window window)
    {
        Activate(window, "Delete chat");
        return Assert.IsType<DeleteChatDialog>(Assert.Single(window.OwnedWindows));
    }

    private static Button Button(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name));

    private static void Activate(Window window, string name)
    {
        window.UpdateLayout();
        var button = Button(window, name);
        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled && button.Focus());
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task InWindow(bool withOtherPeer,
        Func<ChatAppService, MainWindowViewModel, MainWindow, string, CancellationToken, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var dir = Directory.CreateTempSubdirectory("SimpleChatDeleteUi-");
        var db = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, false, false, null, new HeadlessVoicePlatform());
                app.Peers.Upsert(new KnownPeer { PeerId = "morgan", DisplayName = "Morgan" });
                if (withOtherPeer)
                    app.Peers.Upsert(new KnownPeer { PeerId = "riley", DisplayName = "Riley" });
                var shell = new MainWindowViewModel(app, (_, _) => Task.CompletedTask);
                var window = new MainWindow { DataContext = shell };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    await test(app, shell, window, db, timeout.Token);
                }
                finally { window.Close(); }
                return true;
            }, timeout.Token);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={db}");
            SqliteConnection.ClearPool(pool);
            dir.Delete(true);
        }
    }
}
