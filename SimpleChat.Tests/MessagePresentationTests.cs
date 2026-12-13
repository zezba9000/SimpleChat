using System.Text;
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
    public async Task HistoryBubblesShareLeftEdgeAndSupportCopy(bool dark, RawInputModifiers copyModifier)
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
                    var left = timeline.TranslatePoint(default, window)!.Value.X;
                    foreach (var bubble in new[] { sent, received })
                        Assert.Equal(left, bubble.TranslatePoint(default, window)!.Value.X, 1);
                    Assert.NotEqual(Assert.IsAssignableFrom<ISolidColorBrush>(sent.Background).Color,
                        Assert.IsAssignableFrom<ISolidColorBrush>(received.Background).Color);
                    Assert.Contains(sent.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "You");
                    Assert.Contains(received.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == "Morgan");
                    Assert.Equal("File: notes.txt", received.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text);
                    Assert.Null(received.ContextMenu);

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

                    // Hit the code block between the paragraphs as well as the styled text.
                    var codePoint = new Point(start.X + 32, (start.Y + end.Y) / 2);
                    var sentHtml = await CopyBubbleAsync(sent, dark ? codePoint : partial);
                    Assert.Contains("Select <strong>part</strong>", sentHtml);
                    Assert.Contains("<pre><code", sentHtml);
                    Assert.Contains("int n = 1;", sentHtml);

                    var longMessage = new ChatMessageViewModel(new ChatMessage
                    {
                        Id = "long", PeerId = peer.PeerId, Direction = MessageDirection.Inbound,
                        Body = "Hello 🍒 " + new string('x', 420) + "\n\n*Hidden end*", Type = ChatMessageType.Text
                    });
                    chat.Messages.Add(longMessage);
                    using var updated = window.CaptureRenderedFrame();
                    var incoming = bubbles.Single(b => b.DataContext == longMessage);
                    Assert.DoesNotContain("Hidden end", longMessage.PreviewText);
                    var padding = incoming.TranslatePoint(new Point(6, 20), window)!.Value;
                    var receivedHtml = await CopyBubbleAsync(incoming, padding);
                    Assert.Contains("Hello 🍒", receivedHtml);
                    Assert.Contains("<em>Hidden end</em>", receivedHtml);
                    Assert.False(longMessage.IsExpanded);

                    async Task<string> CopyBubbleAsync(Border bubble, Point point)
                    {
                        await window.Clipboard!.ClearAsync();
                        window.MouseMove(point);
                        window.MouseDown(point, MouseButton.Right);
                        window.MouseUp(point, MouseButton.Right);
                        Dispatcher.UIThread.RunJobs();
                        var menu = Assert.IsType<ContextMenu>(bubble.ContextMenu);
                        Assert.True(menu.IsOpen);
                        var copy = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                        Assert.Equal("Copy with formatting", copy.Header);
                        Assert.Same(bubble.DataContext, copy.DataContext);
                        var popup = TopLevel.GetTopLevel(copy)!;
                        popup.UpdateLayout();
                        var click = copy.TranslatePoint(new Point(copy.Bounds.Width / 2, copy.Bounds.Height / 2), popup)!.Value;
                        popup.MouseMove(click);
                        popup.MouseDown(click, MouseButton.Left);
                        popup.MouseUp(click, MouseButton.Left);
                        Assert.False(menu.IsOpen);
                        while (await window.Clipboard.TryGetTextAsync() is null && !chat.HasActionError)
                            await Task.Delay(10, timeout.Token);
                        Assert.Null(chat.ActionError);
                        var message = Assert.IsType<ChatMessageViewModel>(bubble.DataContext);
                        Assert.Equal(message.Text, await window.Clipboard.TryGetTextAsync());
                        var bytes = await window.Clipboard.TryGetValueAsync(MessageClipboard.HtmlFormat);
                        return Encoding.UTF8.GetString(Assert.IsType<byte[]>(bytes));
                    }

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
