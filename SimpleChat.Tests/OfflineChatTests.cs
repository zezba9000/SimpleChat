using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

using Microsoft.Data.Sqlite;

using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

// Avalonia initializes process-wide resources; two headless sessions cannot
// set up different applications concurrently.
[CollectionDefinition(nameof(HeadlessUiCollection), DisableParallelization = true)]
public sealed class HeadlessUiCollection { }

[Collection(nameof(HeadlessUiCollection))]
public class OfflineChatTests
{
    [Fact]
    public Task OfflineDraftSurvivesStorageFailureAndQueuedMessagesCanBeCanceled() =>
        RunHeadlessAsync(async (app, db, ct) =>
            {
                var peer = new KnownPeer { PeerId = "p1", DisplayName = "Alice" };
                app.Peers.Upsert(peer);
                app.History.Insert(new ChatMessage
                {
                    Id = "m1",
                    PeerId = peer.PeerId,
                    Type = ChatMessageType.Text,
                    Direction = MessageDirection.Inbound,
                    Body = new string('a', 401),
                    CreatedUtc = DateTimeOffset.UtcNow
                });
                var window = new Window { Width = 480, Height = 580 };
                var vm = new ChatSessionViewModel(app, peer, () => window);
                window.Content = new ChatView { DataContext = vm };
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    var message = Assert.Single(vm.Messages);
                    var expand = ButtonNamed(window, "Show more");
                    Assert.False(message.IsExpanded);
                    Assert.True(expand.Focus());
                    Stroke(window, PhysicalKey.Space);
                    Assert.True(message.IsExpanded);
                    Assert.Equal(message.Text, message.PreviewText);

                    var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
                    Assert.True(box.Focus());
                    window.KeyTextInput("draft");
                    Assert.True(ButtonNamed(window, "Send").IsEffectivelyEnabled);
                    Assert.True(ButtonNamed(window, "Paste image").IsEffectivelyEnabled);
                    Assert.True(ButtonNamed(window, "Attach file").IsEffectivelyEnabled);

                    // Fail the durable write, not the socket. Until persistence
                    // succeeds the user must be able to retry the same draft.
                    using var storage = new SqliteConnection($"Data Source={db}");
                    storage.Open();
                    using var trigger = storage.CreateCommand();
                    trigger.CommandText = """
                        CREATE TRIGGER reject_test_message BEFORE INSERT ON messages
                        BEGIN SELECT RAISE(ABORT, 'test storage failure'); END
                        """;
                    trigger.ExecuteNonQuery();
                    Stroke(window, PhysicalKey.Enter);
                    await vm.SendTextCommand.ExecutionTask!;
                    Assert.Equal("draft", vm.ComposerText);
                    Assert.True(vm.HasActionError);
                    Assert.Single(app.History.GetForPeer(peer.PeerId));
                    trigger.CommandText = "DROP TRIGGER reject_test_message";
                    trigger.ExecuteNonQuery();

                    var remove = ButtonNamed(window, "×");
                    Assert.StartsWith("Delete received message", AutomationProperties.GetName(remove));
                    Assert.True(remove.Bounds.Width >= 44 && remove.Bounds.Height >= 44);
                    Assert.True(remove.Focus());
                    Stroke(window, PhysicalKey.Space);
                    var dialog = Assert.Single(window.OwnedWindows);
                    Assert.True(ButtonNamed(dialog, "Cancel").IsFocused);
                    Assert.True(ButtonNamed(dialog, "Delete for everyone").IsEffectivelyEnabled);
                    dialog.Close(); // Closing via the title bar must also mean Cancel.
                    Dispatcher.UIThread.RunJobs();
                    Assert.Single(vm.Messages);
                    Assert.Single(app.History.GetForPeer(peer.PeerId));

                    var point = remove.TranslatePoint(new Point(remove.Bounds.Width / 2, remove.Bounds.Height / 2), window)!.Value;
                    using var touch = window.TouchBegin(point);
                    window.TouchEnd(touch, point);
                    Dispatcher.UIThread.RunJobs();
                    dialog = Assert.Single(window.OwnedWindows);
                    var everyone = ButtonNamed(dialog, "Delete for everyone");
                    vm.SetConnected(true);
                    Assert.True(everyone.IsEffectivelyEnabled);
                    vm.SetConnected(false);
                    Assert.True(everyone.IsEffectivelyEnabled);
                    Assert.True(everyone.Focus());
                    Stroke(dialog, PhysicalKey.Space);
                    while (vm.Messages.Count != 0)
                        await Task.Delay(10, ct);
                    Assert.Empty(app.History.GetForPeer(peer.PeerId));
                    Assert.Equal(message.Id, app.History.GetNextPendingDeletion(peer.PeerId));

                    Assert.True(box.Focus());
                    Stroke(window, PhysicalKey.NumPadEnter);
                    while (vm.Messages.Count == 0 || vm.ComposerText.Length != 0)
                        await Task.Delay(10, ct);
                    var queued = Assert.Single(vm.Messages);
                    Assert.True(queued.IsPending);
                    Assert.False(vm.HasActionError);

                    // Navigating back to this conversation restores the badge
                    // from history without relying on the original add event.
                    var reopened = new ChatSessionViewModel(app, peer, () => window);
                    try { Assert.True(Assert.Single(reopened.Messages).IsPending); }
                    finally { reopened.Detach(); }

                    Dispatcher.UIThread.RunJobs();
                    var cancelQueued = ButtonNamed(window, "×");
                    Assert.StartsWith("Delete queued message", AutomationProperties.GetName(cancelQueued));
                    Assert.True(cancelQueued.Focus());
                    Stroke(window, PhysicalKey.Space);
                    dialog = Assert.Single(window.OwnedWindows);
                    Assert.True(ButtonNamed(dialog, "Delete for everyone").IsEffectivelyEnabled);
                    Assert.True(ButtonNamed(dialog, "Delete for me").Focus());
                    Stroke(dialog, PhysicalKey.Space);
                    while (vm.Messages.Count != 0)
                        await Task.Delay(10, ct);
                    Assert.Empty(app.History.GetForPeer(peer.PeerId));
                }
                finally
                {
                    window.Close();
                    vm.Detach();
                }
            });

    [Fact]
    public Task OfflineClearConfirmsScopeAndCanIncludePreviouslyHiddenAttachments() =>
        RunHeadlessAsync(async (app, db, ct) =>
            {
                var peer = new KnownPeer { PeerId = "media-peer", DisplayName = "Morgan" };
                app.Peers.Upsert(peer);
                var window = new Window { Width = 480, Height = 580 };
                var vm = new ChatSessionViewModel(app, peer, () => window);
                window.Content = new ChatView { DataContext = vm };
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    using var image = new WriteableBitmap(new PixelSize(2, 2), new Vector(96, 96),
                        PixelFormat.Bgra8888, AlphaFormat.Premul);
                    await window.Clipboard!.SetBitmapAsync(image);
                    Assert.True(ButtonNamed(window, "Paste image").Focus());
                    Stroke(window, PhysicalKey.Space);
                    await vm.PasteImageCommand.ExecutionTask!;
                    Assert.Null(vm.ActionError);
                    Dispatcher.UIThread.RunJobs();
                    var pasted = Assert.Single(vm.Messages);
                    Assert.True(pasted.IsPending);
                    Assert.NotNull(pasted.Image);

                    var path = Path.Combine(Path.GetDirectoryName(db)!, "report.txt");
                    await File.WriteAllTextAsync(path, "local attachment", ct);
                    var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
                    Assert.NotNull(file);
                    using var data = new DataTransfer();
                    data.Add(DataTransferItem.CreateFile(file));
                    var point = new Point(100, 150);
                    window.DragDrop(point, RawDragEventType.DragEnter, data, DragDropEffects.Copy);
                    window.DragDrop(point, RawDragEventType.DragOver, data, DragDropEffects.Copy);
                    window.DragDrop(point, RawDragEventType.Drop, data, DragDropEffects.Copy);
                    while (vm.Messages.Count != 2)
                        await Task.Delay(10, ct);
                    Assert.Contains(vm.Messages, m => m.IsPending && m.IsFile && m.FileName == "report.txt");

                    vm.ComposerText = "Unsubmitted draft";
                    Window OpenClearDialog()
                    {
                        Assert.True(ButtonNamed(window, "Clear history").Focus());
                        Stroke(window, PhysicalKey.Space);
                        return Assert.IsType<ClearHistoryDialog>(Assert.Single(window.OwnedWindows));
                    }
                    void DismissWith(Window dialog, PhysicalKey key)
                    {
                        dialog.KeyPressQwerty(key, RawInputModifiers.None);
                        window.KeyReleaseQwerty(key, RawInputModifiers.None); // dialog closed on key-down
                        Dispatcher.UIThread.RunJobs();
                    }
                    var ids = vm.Messages.Select(m => m.Id).ToArray();
                    var snapshot = vm.Messages.Single(m => m.IsFile).Message.FilePath;
                    var dialog = OpenClearDialog();
                    Assert.True(ButtonNamed(dialog, "Cancel").IsFocused);
                    DismissWith(dialog, PhysicalKey.Enter);
                    Assert.Empty(window.OwnedWindows);
                    DismissWith(OpenClearDialog(), PhysicalKey.Escape);
                    OpenClearDialog().Close(); // Title-bar close is also Cancel.
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(2, vm.Messages.Count);
                    Assert.True(File.Exists(snapshot));
                    Assert.Null(app.History.GetNextPendingDeletion(peer.PeerId));

                    dialog = OpenClearDialog();
                    Assert.True(ButtonNamed(dialog, "Clear for me").Focus());
                    Stroke(dialog, PhysicalKey.Space);
                    while (vm.Messages.Count != 0) await Task.Delay(10, ct);
                    Assert.Empty(vm.Messages);
                    Assert.Empty(app.History.GetForPeer(peer.PeerId));
                    Assert.False(File.Exists(snapshot));
                    Assert.Null(app.History.GetNextPendingDeletion(peer.PeerId));

                    // The button still works with no visible rows, so a private
                    // clear does not make the peer's copies unreachable.
                    dialog = OpenClearDialog();
                    Assert.True(ButtonNamed(dialog, "Clear for everyone").Focus());
                    Stroke(dialog, PhysicalKey.Space);
                    while (app.History.GetNextPendingDeletion(peer.PeerId) is null) await Task.Delay(10, ct);
                    Assert.All(ids, id => Assert.True(app.History.HasReceived(id, peer.PeerId)));
                    Assert.Equal("Unsubmitted draft", vm.ComposerText);
                    Assert.True(File.Exists(path));
                }
                finally
                {
                    window.Close();
                    vm.Detach();
                }
            });

    [Fact]
    public Task HistoryRemainsAuthoritativeWhenNotificationsOverlapDeleteOrClear() =>
        RunHeadlessAsync(async (app, _, _) =>
            {
                var alice = new KnownPeer { PeerId = "alice", DisplayName = "Alice" };
                var bob = new KnownPeer { PeerId = "bob", DisplayName = "Bob" };
                foreach (var peer in new[] { alice, bob })
                {
                    app.Peers.Upsert(peer);
                    app.History.Insert(new ChatMessage
                    {
                        Id = "same-id",
                        PeerId = peer.PeerId,
                        Direction = MessageDirection.Inbound,
                        Type = ChatMessageType.Text,
                        Body = peer.DisplayName,
                        CreatedUtc = DateTimeOffset.UtcNow
                    });
                }

                var chat = new ChatSessionViewModel(app, alice, () => null);
                try
                {
                    await app.DeleteMessageAsync("same-id", bob.PeerId, forPeer: false);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("Alice", Assert.Single(chat.Messages).Text);

                    // Clear after the write but before the posted add is processed.
                    app.MessageAdded += (_, _) => Dispatcher.UIThread.Post(
                        () => chat.ClearHistory(DeleteMessageChoice.ForMe), DispatcherPriority.Send);
                    await app.SendTextAsync(alice.PeerId, "Cleared while UI notification is pending");
                    Dispatcher.UIThread.RunJobs();
                    Assert.Empty(app.History.GetForPeer(alice.PeerId));
                    Assert.Empty(chat.Messages);
                }
                finally { chat.Detach(); }
            });

    private static async Task RunHeadlessAsync(Func<ChatAppService, string, CancellationToken, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var directory = Directory.CreateTempSubdirectory("SimpleChatOffline-");
        var db = Path.Combine(directory.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db);
                await test(app, db, timeout.Token);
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

    private static Button ButtonNamed(Window window, string label) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));

    private static void Stroke(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }
}
