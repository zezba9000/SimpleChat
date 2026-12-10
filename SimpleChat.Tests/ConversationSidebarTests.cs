using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class ConversationSidebarTests
{
    [Fact]
    public async Task NamesEllipsizeWithinTheRailAndUpdateOnRename()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var dir = Directory.CreateTempSubdirectory("SimpleChatRail-");
        var db = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, false, false, null, new HeadlessVoicePlatform());
                string longName = new('W', 128);
                app.Peers.Upsert(new KnownPeer { PeerId = "one", DisplayName = longName });
                app.Peers.Upsert(new KnownPeer { PeerId = "two", DisplayName = "Lee" });
                var shell = new MainWindowViewModel(app, (_, _) => Task.CompletedTask);
                var window = new MainWindow { DataContext = shell };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    var list = window.GetVisualDescendants().OfType<ListBox>()
                        .Single(l => AutomationProperties.GetName(l) == "Conversations");
                    var first = shell.Peers.Single(p => p.Peer.PeerId == "one");
                    var second = shell.Peers.Single(p => p.Peer.PeerId == "two");
                    Assert.Equal(longName, first.DisplayName);
                    AssertRow(list, first, collapsed: true);
                    AssertRow(list, second, collapsed: false);
                    var originalWidth = list.Bounds.Width;

                    window.Width = window.MinWidth;
                    first.DisplayName = "Sam";
                    first.IsOnline = true;
                    second.DisplayName = longName;
                    using var updated = window.CaptureRenderedFrame();
                    Assert.NotNull(updated);
                    Assert.Equal(window.MinWidth, window.ClientSize.Width);
                    Assert.Equal(originalWidth, list.Bounds.Width);
                    AssertRow(list, first, collapsed: false);
                    AssertRow(list, second, collapsed: true);
                    AssertFullTooltip(window, Assert.IsType<ListBoxItem>(list.ContainerFromItem(second)), second.PeerHint);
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

    private static void AssertRow(ListBox list, PeerListItemViewModel peer, bool collapsed)
    {
        var row = Assert.IsType<ListBoxItem>(list.ContainerFromItem(peer));
        var labels = row.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var name = labels.Single(t => t.Text == peer.DisplayName);
        var status = labels.Single(t => t.Text == (peer.IsOnline ? "Online" : "Offline"));
        var dot = row.GetVisualDescendants().OfType<Ellipse>().Single();
        Assert.Equal(peer.IsOnline, dot.Classes.Contains("online"));
        Assert.Equal(TextTrimming.CharacterEllipsis, name.TextTrimming);
        Assert.Equal(collapsed, Assert.Single(name.TextLayout.TextLines).HasCollapsed);

        var viewer = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Assert.True(viewer.Extent.Width <= viewer.Viewport.Width + 1);
        Assert.InRange(list.Bounds.Width, 1, 224);
        foreach (var control in new Control[] { row, dot, name, status })
        {
            Assert.True(control.IsEffectivelyVisible && control.Bounds.Width > 0);
            var left = control.TranslatePoint(default, list)!.Value.X;
            Assert.InRange(left, 0, list.Bounds.Width);
            Assert.InRange(left + control.Bounds.Width, 0, list.Bounds.Width + 1);
        }

        var automationPeer = ControlAutomationPeer.CreatePeerForElement(row)!;
        Assert.Equal(peer.DisplayName, automationPeer.GetName());
        Assert.Equal(status.Text, automationPeer.GetItemStatus());
        var hint = Assert.IsType<string>(ToolTip.GetTip(row));
        Assert.Contains(peer.DisplayName, hint);
        Assert.Contains($"Peer ID: {peer.Peer.PeerId}", hint);
    }

    private static void AssertFullTooltip(Window window, ListBoxItem row, string expected)
    {
        // Use the window's overlay so the popup is part of the headless visual tree.
        ToolTip.SetShouldUseOverlayLayer(row, true);
        ToolTip.SetIsOpen(row, true);
        try
        {
            using var frame = window.CaptureRenderedFrame();
            var tip = window.GetVisualDescendants().OfType<ToolTip>().Single();
            var text = tip.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(expected, text.Text);
            Assert.InRange(tip.Bounds.Width, 1, window.ClientSize.Width);
            Assert.True(text.TextLayout.TextLines.Count > 2); // Name wraps; the ID is on its own line.
            Assert.All(text.TextLayout.TextLines, line =>
            {
                Assert.False(line.HasCollapsed);
                Assert.InRange(line.Width, 0, text.Bounds.Width + 1);
            });
        }
        finally { ToolTip.SetIsOpen(row, false); }
    }
}
