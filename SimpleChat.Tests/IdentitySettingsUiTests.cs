using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class IdentitySettingsUiTests
{
    [Fact]
    public Task EditorPreservesDraftAndAllows128UnicodeScalarsThenResetsToComputerName() =>
        InSettings(async (app, settings, view, window, _) =>
        {
            var editor = view.FindControl<TextBox>("DisplayNameEditor")!;
            var save = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save name"));
            var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(save.Command);
            Assert.False(save.IsEffectivelyEnabled);
            Assert.Equal(Environment.MachineName, editor.PlaceholderText);
            AssertVisible(view, $"Current name: {Environment.MachineName}");

            var boundary = string.Concat(Enumerable.Repeat("🦊", 128));
            Assert.True(editor.Focus());
            window.KeyTextInput(boundary);
            settings.Refresh();
            Assert.Equal(boundary, editor.Text);
            Assert.True(save.IsEffectivelyEnabled);
            Assert.Null(app.Identity.CustomDisplayName);

            window.KeyTextInput("🦊");
            settings.Refresh();
            Assert.Equal(boundary + "🦊", editor.Text);
            Assert.False(save.IsEffectivelyEnabled);
            Assert.Contains("128", settings.DisplayNameFeedback);
            AssertVisible(view, settings.DisplayNameFeedback);
            await command.ExecuteAsync(null);
            Assert.Null(app.Identity.CustomDisplayName);

            editor.SelectAll();
            window.KeyTextInput(boundary);
            await command.ExecuteAsync(null);
            Assert.Equal(boundary, app.Identity.CustomDisplayName);
            AssertVisible(view, $"Current name: {boundary}");
            AssertVisible(view, $"Computer name (default): {Environment.MachineName}");
            Assert.False(save.IsEffectivelyEnabled);
            Assert.Equal(boundary, new SettingsViewModel(app).DisplayNameDraft);

            editor.SelectAll();
            window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
            settings.Refresh();
            Assert.Equal(string.Empty, editor.Text);
            Assert.True(save.IsEffectivelyEnabled);
            AssertVisible(view, $"Current name: {boundary}");
            await command.ExecuteAsync(null);
            Assert.Null(app.Identity.CustomDisplayName);
            AssertVisible(view, $"Current name: {Environment.MachineName}");
            AssertVisible(view, "Computer name restored.");
            Assert.False(save.IsEffectivelyEnabled);
        });

    [Fact]
    public Task FailedSaveRetainsTheDraftAndEffectiveNameForRetry() =>
        InSettings(async (app, settings, view, _, path) =>
        {
            await app.SetDisplayNameAsync("Previous name");
            settings.Refresh();
            Assert.Equal("Previous name", settings.DisplayNameDraft);
            settings.DisplayNameDraft = "Replacement";

            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var sql = connection.CreateCommand();
            sql.CommandText = """
                CREATE TRIGGER reject_test_save BEFORE UPDATE ON local_identity
                BEGIN SELECT RAISE(FAIL, 'test write failure'); END
                """;
            sql.ExecuteNonQuery();
            await settings.SaveDisplayNameCommand.ExecuteAsync(null);
            settings.Refresh();
            Assert.Equal("Previous name", app.Identity.CustomDisplayName);
            AssertVisible(view, "Current name: Previous name");
            Assert.Equal("Replacement", settings.DisplayNameDraft);
            Assert.Contains("test write failure", settings.DisplayNameFeedback);
            AssertVisible(view, settings.DisplayNameFeedback);
            Assert.True(settings.SaveDisplayNameCommand.CanExecute(null));

            sql.CommandText = "DROP TRIGGER reject_test_save";
            sql.ExecuteNonQuery();
            await settings.SaveDisplayNameCommand.ExecuteAsync(null);
            Assert.Equal("Replacement", app.Identity.CustomDisplayName);
            AssertVisible(view, "Current name: Replacement");
            AssertVisible(view, "Display name saved.");
        });

    private static void AssertVisible(SettingsView view, string text)
    {
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), b => b.IsEffectivelyVisible && b.Text == text);
    }

    private static async Task InSettings(Func<ChatAppService, SettingsViewModel, SettingsView, Window, string, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var dir = Directory.CreateTempSubdirectory("SimpleChatIdentityUI-");
        var path = Path.Combine(dir.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(path, false, false, null, new HeadlessVoicePlatform());
                var settings = new SettingsViewModel(app);
                var view = new SettingsView { DataContext = settings };
                var window = new Window { Content = view, Width = 700, Height = 800 };
                window.Show();
                try { await test(app, settings, view, window, path); }
                finally { window.Close(); }
                return true;
            }, timeout.Token);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={path}");
            SqliteConnection.ClearPool(pool);
            dir.Delete(true);
        }
    }
}
