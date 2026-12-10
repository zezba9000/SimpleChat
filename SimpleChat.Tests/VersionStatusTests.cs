using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Headless;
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
public sealed class VersionStatusTests
{
    [Fact]
    public async Task ManualConnectionShowsBothVersionsOrExplainsMissingVersion()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("SimpleChatVersionUi-");
        var db = Path.Combine(directory.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, false, false, null, new HeadlessVoicePlatform());
                var shell = new MainWindowViewModel(app, (_, _) => Task.CompletedTask);
                var window = new MainWindow { DataContext = shell };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    Assert.EndsWith($"v{AppRelease.Version}", window.Title);
                    using var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    var otherVersion = AppRelease.Version == "2.0.0" ? "2.0.1" : "2.0.0";
                    foreach (var reply in new ProtocolMessage[]
                    {
                        new AuthDenyMessage { VersionMismatch = true, AppVersion = otherVersion },
                        new AuthAcceptMessage { PeerId = "old", DisplayName = "Old client" },
                        new AuthDenyMessage()
                    })
                    {
                        var connecting = shell.NewConnectionCommand.ExecuteAsync(null);
                        var dialog = Assert.IsType<NewConnectionDialog>(Assert.Single(window.OwnedWindows));
                        dialog.Close(listener.LocalEndpoint.ToString());
                        using var peer = await listener.AcceptTcpClientAsync(ct);
                        var stream = peer.GetStream();
                        var hello = Assert.IsType<AuthHelloMessage>(await MessageFramer.ReadFrameAsync(stream, null, ct));
                        var cipher = new AesCipher(Convert.FromBase64String(hello.SessionKeyBase64));
                        await MessageFramer.WriteFrameAsync(stream, reply, cipher, ct);
                        await connecting.WaitAsync(ct);
                        Dispatcher.UIThread.RunJobs();
                        if (reply is AuthDenyMessage { VersionMismatch: false })
                            Assert.Contains("declined or closed", shell.StatusText);
                        else
                        {
                            Assert.Contains("version mismatch", shell.StatusText);
                            Assert.Contains($"local: {AppRelease.Version}", shell.StatusText);
                            Assert.Contains(reply is AuthDenyMessage ? $"peer: {otherVersion}" : "peer: not reported", shell.StatusText);
                        }
                        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                            label => label.IsEffectivelyVisible && label.Text == shell.StatusText);
                        Assert.Empty(shell.Peers);
                    }
                }
                finally { window.Close(); }
                return true;
            }, ct);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={db}");
            SqliteConnection.ClearPool(pool);
            directory.Delete(true);
        }
    }
}
