using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Networking;
using SimpleChat.Services;
using SimpleChat.ViewModels;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class ChatWindowTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().WithInterFont().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ComposerAndDeletionChoicesWorkFromTheWindow(bool dark)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var dir = Directory.CreateTempSubdirectory("SimpleChatUI-");
        var db = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, true, true, null, new HeadlessVoicePlatform());
                var shell = new MainWindowViewModel(app, (_, _) => Task.CompletedTask);
                var window = new MainWindow
                {
                    DataContext = shell,
                    RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
                };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    Assert.Same(shell.Settings, shell.CurrentPage);
                    // This peer speaks the real protocol on loopback; no router or user profile is used.
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    var connect = app.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct);
                    using var other = await listener.AcceptTcpClientAsync(ct);
                    var stream = other.GetStream();
                    var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct));
                    var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
                    await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
                    {
                        AppVersion = AppRelease.Version,
                        PeerId = Guid.NewGuid().ToString("N"), DisplayName = "Morgan", SupportsDeleteReceipts = true
                    }, cipher, ct);
                    await connect;
                    while (shell.CurrentPage is not ChatSessionViewModel { IsConnected: true })
                        await Task.Delay(10, ct);

                    var chat = (ChatSessionViewModel)shell.CurrentPage;
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    var composer = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.AcceptsReturn);
                    Assert.True(composer.Focus());
                    window.KeyTextInput("First line");
                    Stroke(window, PhysicalKey.Enter, RawInputModifiers.Shift);
                    window.KeyTextInput("second line");
                    Stroke(window, PhysicalKey.Enter);
                    var sent = Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, ct));
                    Assert.Equal("First line\nsecond line", sent.Text.ReplaceLineEndings("\n"));
                    while (chat.Messages.Count != 1 || chat.Messages[0].IsPending || chat.ComposerText.Length != 0)
                        await Task.Delay(10, ct);
                    Assert.Equal("", chat.ComposerText);
                    Dispatcher.UIThread.RunJobs();

                    var delete = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "×"));
                    Click(window, delete);
                    var dialog = Assert.Single(window.OwnedWindows);
                    dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                    Assert.Empty(window.OwnedWindows);
                    Assert.Single(app.History.GetForPeer(chat.PeerId));

                    Click(window, delete);
                    dialog = Assert.Single(window.OwnedWindows);
                    Click(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Delete for everyone")));
                    var deleted = Assert.IsType<DeleteMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, ct));
                    Assert.Equal(sent.MessageId, deleted.MessageId);
                    await MessageFramer.WriteFrameAsync(stream, new DeleteReceiptMessage { MessageId = deleted.MessageId }, cipher, ct);
                    while (chat.Messages.Count != 0)
                        await Task.Delay(10, ct);
                    Assert.Empty(app.History.GetForPeer(chat.PeerId));

                    // Incoming messages can still be removed locally after a disconnect.
                    await MessageFramer.WriteFrameAsync(stream, new TextMessage
                    {
                        MessageId = Guid.NewGuid().ToString("N"), CreatedUtc = DateTimeOffset.UtcNow,
                        Text = "See you tomorrow!"
                    }, cipher, ct);
                    other.Close();
                    while (chat.Messages.Count != 1 || chat.IsConnected)
                        await Task.Delay(10, ct);
                    Dispatcher.UIThread.RunJobs();
                    Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "×")));
                    dialog = Assert.Single(window.OwnedWindows);
                    var buttons = dialog.GetVisualDescendants().OfType<Button>().ToArray();
                    Assert.True(buttons.Single(b => Equals(b.Content, "Delete for everyone")).IsEnabled);
                    Click(dialog, buttons.Single(b => Equals(b.Content, "Delete for me")));
                    while (chat.Messages.Count != 0)
                        await Task.Delay(10, ct);
                    Assert.Empty(app.History.GetForPeer(chat.PeerId));

                    await AssertOfflineSubmitAndReconnectAsync(app, chat, window, composer, listener, ct);
                    Assert.Equal("Morgan (renamed)", Assert.Single(shell.Peers).DisplayName);
                    Assert.Equal("Morgan (renamed)", chat.DisplayName);
                    var previous = Logger.Sink;
                    var bindings = new BindingWarnings();
                    Logger.Sink = bindings;
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                            b => b.Classes.Contains("caption") && b.IsEffectivelyVisible && b.Text == chat.DisplayName);
                        Click(window, window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Settings")));
                        Assert.Same(shell.Settings, shell.CurrentPage);
                        window.UpdateLayout();
                        shell.SelectedPeer = shell.Peers.Single();
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        Assert.Empty(bindings.Messages);
                    }
                    finally { Logger.Sink = previous; }
                }
                finally
                {
                    window.Close();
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

    private static async Task AssertOfflineSubmitAndReconnectAsync(ChatAppService app, ChatSessionViewModel chat,
        Window window, TextBox composer, TcpListener listener, CancellationToken ct)
    {
        Assert.False(chat.IsConnected);
        Assert.True(composer.Focus());
        window.KeyTextInput("Send when online");
        Stroke(window, PhysicalKey.Enter);
        while (chat.Messages.Count == 0 || chat.ComposerText.Length != 0)
            await Task.Delay(10, ct);
        var queued = Assert.Single(chat.Messages);
        Assert.True(queued.IsPending);
        Dispatcher.UIThread.RunJobs();
        var badge = window.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Text == "Queued");
        Assert.True(badge.IsEffectivelyVisible);
        window.KeyTextInput("Not ready to send");

        await app.SetDisplayNameAsync("New local name");
        var connect = app.Connections.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        using var remote = await listener.AcceptTcpClientAsync(ct);
        var stream = remote.GetStream();
        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct));
        Assert.Equal("New local name", hello.DisplayName);
        var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
        await MessageFramer.WriteFrameAsync(stream, new AuthAcceptMessage
        {
            AppVersion = AppRelease.Version,
            PeerId = chat.PeerId, DisplayName = "Morgan (renamed)", SupportsReceipts = true
        }, cipher, ct);
        await connect;
        var sent = Assert.IsType<TextMessage>(await MessageFramer.ReadFrameAsync(stream, cipher, ct));
        Assert.Equal(queued.Id, sent.MessageId);
        Assert.Equal("Send when online", sent.Text);
        while (!chat.IsConnected)
            await Task.Delay(10, ct);
        Assert.True(queued.IsPending);
        await MessageFramer.WriteFrameAsync(stream, new MessageReceipt { MessageId = sent.MessageId }, cipher, ct);
        while (queued.IsPending)
            await Task.Delay(10, ct);
        Dispatcher.UIThread.RunJobs();
        Assert.False(badge.IsEffectivelyVisible);
        Assert.Equal("Not ready to send", chat.ComposerText);
        Assert.False(Assert.Single(app.History.GetForPeer(chat.PeerId)).IsPending);

        // History repair can deliver older messages after the current ones.
        // Even tied timestamps must sort identically live and after reopening.
        foreach (var id in new[] { "later-id", "earlier-id" })
            await MessageFramer.WriteFrameAsync(stream, new TextMessage
            { MessageId = id, Text = id, CreatedUtc = DateTimeOffset.UnixEpoch }, cipher, ct);
        while (chat.Messages.Count != 3) await Task.Delay(10, ct);
        var order = new[] { "earlier-id", "later-id", queued.Id };
        Assert.Equal(order, chat.Messages.Select(m => m.Id));
        Assert.Equal(order, app.History.GetForPeer(chat.PeerId).Select(m => m.Id));
    }

    private sealed class BindingWarnings : ILogSink
    {
        public readonly List<string> Messages = [];
        public bool IsEnabled(LogEventLevel level, string area) => area == LogArea.Binding && level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Messages.Add(messageTemplate);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] values) =>
            Messages.Add($"{messageTemplate}: {string.Join(" | ", values)}");
    }

    private static void Stroke(Window window, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Button button)
    {
        window.UpdateLayout();
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }
}
