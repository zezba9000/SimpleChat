using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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
    public async Task OfflineDraftAndLocalDeleteWorkWithKeyboardAndTouch()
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
                var peer = new KnownPeer { PeerId = "p1", DisplayName = "Alice" };
                app.History.Insert(new ChatMessage
                {
                    Id = "m1", PeerId = peer.PeerId, Type = ChatMessageType.Text,
                    Direction = MessageDirection.Inbound, Body = new string('a', 401),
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
                    Stroke(window, PhysicalKey.NumPadEnter);
                    Assert.Equal("draft", vm.ComposerText);
                    Assert.False(ButtonNamed(window, "Send").IsEffectivelyEnabled);
                    // A UI connection notification can lag behind the real connection.
                    vm.SetConnected(true);
                    Stroke(window, PhysicalKey.Enter);
                    Assert.False(vm.IsConnected);
                    Assert.Equal("draft", vm.ComposerText);
                    Assert.True(vm.HasActionError);
                    Assert.Single(app.History.GetForPeer(peer.PeerId));

                    var remove = ButtonNamed(window, "×");
                    Assert.StartsWith("Delete received message", AutomationProperties.GetName(remove));
                    Assert.True(remove.Bounds.Width >= 44 && remove.Bounds.Height >= 44);
                    Assert.True(remove.Focus());
                    Stroke(window, PhysicalKey.Space);
                    var dialog = Assert.Single(window.OwnedWindows);
                    Assert.True(ButtonNamed(dialog, "Cancel").IsFocused);
                    Assert.False(ButtonNamed(dialog, "Delete for everyone").IsEffectivelyEnabled);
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
                    Assert.False(everyone.IsEffectivelyEnabled);
                    Assert.True(ButtonNamed(dialog, "Delete for me").Focus());
                    Stroke(dialog, PhysicalKey.Space);
                    while (vm.Messages.Count != 0)
                        await Task.Delay(10, timeout.Token);
                    Assert.Empty(app.History.GetForPeer(peer.PeerId));
                }
                finally
                {
                    window.Close();
                    vm.Detach();
                }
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
