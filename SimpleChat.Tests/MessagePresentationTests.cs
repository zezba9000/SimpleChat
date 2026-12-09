using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ColorTextBlock.Avalonia;
using Markdown.Avalonia;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class MessagePresentationTests
{
    [Theory]
    [InlineData(false, RawInputModifiers.Control)]
    [InlineData(true, RawInputModifiers.Meta)]
    public async Task HistoryBubblesShareRightEdgeAndSupportCopy(bool dark, RawInputModifiers copyModifier)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var dir = Directory.CreateTempSubdirectory("SimpleChatPresentation-");
        var db = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db);
                var peer = new KnownPeer { PeerId = "peer", DisplayName = "Morgan" };
                app.Peers.Upsert(peer);
                app.History.Insert(new ChatMessage
                {
                    Id = "sent", PeerId = peer.PeerId, Direction = MessageDirection.Outbound,
                    Body = "Select **part** of this message\n\n```cs\nint n = 1;\n```\n\nLast paragraph", Type = ChatMessageType.Text
                });
                app.History.Insert(new ChatMessage
                {
                    Id = "received", PeerId = peer.PeerId, Direction = MessageDirection.Inbound,
                    FileName = "notes.txt", Type = ChatMessageType.File
                });
                var window = new Window
                {
                    Width = 850, Height = 580, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
                };
                var chat = new ChatSessionViewModel(app, peer, () => window);
                window.Content = new ChatView { DataContext = chat };
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    var bubbles = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("message"));
                    var sent = bubbles.Single(b => b.Classes.Contains("outbound"));
                    var received = bubbles.Single(b => !b.Classes.Contains("outbound"));
                    var timeline = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "MessageList");
                    var right = timeline.TranslatePoint(new Point(timeline.Bounds.Width, 0), window)!.Value.X;
                    foreach (var bubble in new[] { sent, received })
                        Assert.Equal(right, bubble.TranslatePoint(new Point(bubble.Bounds.Width, 0), window)!.Value.X, 1);
                    Assert.NotEqual(Assert.IsAssignableFrom<ISolidColorBrush>(sent.Background).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(received.Background).Color);
                    Assert.Contains(sent.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "You");
                    Assert.Contains(received.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "Morgan");
                    Assert.Equal("File: notes.txt", received.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);

                    // Drag across part of the rendered paragraph, including the bold word.
                    var viewer = sent.GetVisualDescendants().OfType<MarkdownScrollViewer>().Single();
                    var paragraphs = viewer.GetVisualDescendants().OfType<CTextBlock>().ToArray();
                    var first = paragraphs.Single(p => p.Text.StartsWith("Select"));
                    var last = paragraphs.Single(p => p.Text == "Last paragraph");
                    var start = first.TranslatePoint(new Point(1, first.Bounds.Height / 2), window)!.Value;
                    var partial = start + new Vector(85, 0);
                    var copied = await CopyRangeAsync(dark ? partial : start, dark ? start : partial);
                    Assert.StartsWith("Select part", copied);
                    Assert.DoesNotContain("message", copied);

                    // Selecting across blocks must not lose the intervening highlighted code.
                    var end = last.TranslatePoint(new Point(last.Bounds.Width - 1, last.Bounds.Height / 2), window)!.Value;
                    var all = await CopyRangeAsync(start, end);
                    Assert.Contains("Select part of this message", all);
                    Assert.Contains("int n = 1;", all);
                    Assert.EndsWith("Last paragraph", all);

                    async Task<string?> CopyRangeAsync(Point from, Point to)
                    {
                        window.MouseMove(from);
                        window.MouseDown(from, MouseButton.Left);
                        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
                        window.MouseUp(to, MouseButton.Left);
                        window.KeyPressQwerty(PhysicalKey.C, copyModifier);
                        window.KeyReleaseQwerty(PhysicalKey.C, copyModifier);
                        Dispatcher.UIThread.RunJobs();
                        return (await window.Clipboard!.TryGetTextAsync())?.Trim();
                    }
                }
                finally
                {
                    window.Close();
                    chat.Detach();
                }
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
