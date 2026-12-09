using System.Net.Http;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SimpleUpdate.Integrations;

namespace SimpleChat.Tests;

// All three desktop apps link the same button. Exercise it with no network or real installer.
[Collection(nameof(HeadlessUiCollection))]
public class UpdateButtonTests
{
    [Fact]
    public async Task SilentOfferRequiresConsentAndHandsOffOnlyOnce()
    {
        await InWindow(async (window, button, ct) =>
        {
            var checks = 0;
            var installs = 0;
            var result = new TaskCompletionSource<UpdateButton.Offer?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var installed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdateButton.Attach(window, button, "Restarting closes active sessions.", _ =>
            {
                checks++;
                return result.Task;
            });
            window.Show();
            Assert.Equal(1, checks);
            Assert.Empty(window.OwnedWindows);
            result.SetResult(new("1.2.3", _ => { installs++; return installed.Task; }));
            await Until(() => Equals(button.Content, "Update available…"), ct);
            Assert.Empty(window.OwnedWindows);
            Click(button);
            var prompt = Assert.Single(window.OwnedWindows);
            Assert.Equal("Install version 1.2.3?", prompt.Title);
            Assert.Contains(prompt.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Restarting closes active sessions.");
            Click(FindButton(prompt, "Not now"));
            await Until(() => button.IsEnabled, ct);
            Assert.Equal(0, installs);

            Click(button);
            Click(FindButton(Assert.Single(window.OwnedWindows), "Install and restart"));
            await Until(() => installs == 1, ct);
            Click(button);
            installed.SetResult();
            await Until(() => Equals(button.Content, "Restarting…"), ct);
            Click(button);
            Assert.Equal(1, checks);
            Assert.Equal(1, installs);
            Assert.True(window.IsVisible); // The caller must not close itself after handoff.
            Assert.False(button.IsEnabled);
            Assert.Empty(window.OwnedWindows);
        });
    }

    [Fact]
    public async Task ManualCheckJoinsStartupCheckAndCanRetryOfflineAndFailedInstall()
    {
        await InWindow(async (window, button, ct) =>
        {
            var checks = 0;
            var result = new TaskCompletionSource<UpdateButton.Offer?>(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdateButton.Attach(window, button, "Restarting closes active sessions.", _ =>
                ++checks switch
                {
                    1 => result.Task,
                    2 => Task.FromException<UpdateButton.Offer?>(new HttpRequestException("Host unreachable")),
                    _ => Task.FromResult<UpdateButton.Offer?>(new("1.2.3",
                        _ => Task.FromException(new IOException("Install directory is read-only."))))
                });
            window.Show();
            Click(button);
            Click(button);
            Assert.Equal(1, checks);
            result.SetResult(null);
            async Task DismissResult(string message)
            {
                await Until(() => window.OwnedWindows.Any(), ct);
                var dialog = Assert.Single(window.OwnedWindows);
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), t => t.Text?.Contains(message) == true);
                Click(FindButton(dialog, "OK"));
                await Until(() => button.IsEnabled, ct);
            }
            await DismissResult("No newer update");
            Click(button);
            await DismissResult("Check your internet connection");
            Click(button);
            Click(FindButton(Assert.Single(window.OwnedWindows), "Install and restart"));
            await DismissResult("Install directory is read-only");
            Assert.Equal(3, checks);
            Assert.Equal("Check for updates", button.Content);
        });
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static Button FindButton(Window window, string label) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));

    private static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(10, ct);
    }

    private static async Task InWindow(Func<Window, Button, CancellationToken, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await session.Dispatch(async () =>
        {
            var button = new Button { Content = "Check for updates" };
            var window = new Window { Content = button };
            try { await test(window, button, timeout.Token); }
            finally { window.Close(); }
            return true;
        }, timeout.Token);
    }
}
