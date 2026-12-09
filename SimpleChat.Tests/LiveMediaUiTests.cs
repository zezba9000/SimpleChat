using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Models;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;
using SkiaSharp;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class LiveMediaUiTests
{
    [Fact]
    public Task StartsAreCapabilityGatedAndIndependentStopsFollowTheUserToSettings() =>
        InWindow((_, shell, window, media, _) =>
        {
            var live = Button(window, "Live…");
            Click(window, live);
            var menu = Assert.IsType<Flyout>(live.Flyout);
            Assert.True(menu.IsOpen);
            var menuItems = Assert.IsType<StackPanel>(menu.Content);
            var share = Button(menuItems, "Share my screen");
            var voice = Button(menuItems, "Start voice call");
            Assert.False(share.IsEffectivelyEnabled);
            Assert.False(voice.IsEffectivelyEnabled);
            media.Supported = true;
            shell.Live.Refresh("morgan");
            Assert.True(share.IsEffectivelyEnabled && voice.IsEffectivelyEnabled);
            share.Command!.Execute(null);
            Assert.False(share.IsEffectivelyEnabled);
            Assert.True(voice.IsEffectivelyEnabled);
            voice.Command!.Execute(null);
            menu.Hide();
            shell.ShowSettingsCommand.Execute(null);
            foreach (var kind in new[] { LiveKind.Screen, LiveKind.Voice })
                media.Change(kind, media.State("morgan", kind) with { Phase = LivePhase.Active });
            Dispatcher.UIThread.RunJobs();
            Assert.True(Button(window, "End call").IsEffectivelyVisible);
            Assert.True(Button(window, "Stop sharing").IsEffectivelyVisible);
            Assert.Empty(window.OwnedWindows); // Starting a voice call or sharing never opens a viewer.
            media.Change(LiveKind.Screen, media.State("morgan", LiveKind.Screen) with { Control = ControlPhase.Granted });
            Click(window, Button(window, "Revoke control"));
            Assert.Equal(ControlPhase.Off, media.State("morgan", LiveKind.Screen).Control);
            Click(window, Button(window, "Stop sharing"));
            Assert.Equal(LivePhase.Active, media.State("morgan", LiveKind.Voice).Phase);
            Click(window, Button(window, "End call"));
            Assert.Empty(shell.Live.Activities);
            Assert.Same(shell.Settings, shell.CurrentPage);
            return Task.CompletedTask;
        });

    [Fact]
    public Task IncomingDialogsExplainEachPermissionAndCancelWhenWithdrawnOrWindowCloses() =>
        InWindow(async (app, shell, window, _, ct) =>
        {
            shell.ShowSettingsCommand.Execute(null);
            var confirm = app.LiveMedia.ConfirmAsync!;
            var voice = new LiveInvite("morgan", "Morgan", LiveKind.Voice, false);
            var screen = voice with { Kind = LiveKind.Screen };
            foreach (var (invite, action, accepted) in new[] { (voice, "Answer call", true),
                         (screen, "View screen", true), (screen with { IsControlRequest = true }, "Allow control", false) })
            {
                var answer = Task.Run(() => confirm(invite, ct), ct);
                var dialog = await WaitDialog(window, ct);
                Assert.True(Button(dialog, action).IsEffectivelyVisible);
                Click(dialog, Button(dialog, accepted ? action : "Decline"));
                Assert.Equal(accepted, await answer.WaitAsync(ct));
                Assert.Same(shell.Settings, shell.CurrentPage);
            }
            using var withdrawn = new CancellationTokenSource();
            var open = confirm(screen, withdrawn.Token);
            await WaitDialog(window, ct);
            using var queued = new CancellationTokenSource();
            var waiting = confirm(voice, queued.Token);
            queued.Cancel();
            Assert.False(await waiting.WaitAsync(ct));
            Assert.Single(window.OwnedWindows);
            withdrawn.Cancel();
            Assert.False(await open.WaitAsync(ct));
            Assert.Empty(window.OwnedWindows);
            open = confirm(voice, ct);
            await WaitDialog(window, ct);
            window.Close();
            Assert.False(await open.WaitAsync(ct));
            Assert.False(await confirm(screen, ct));
        });

    [Fact]
    public Task ViewerScalesFramesGuardsInputAndLeavesReplacementSessionsAlone() =>
        InWindow(async (_, shell, window, media, _) =>
        {
            var screen = new LiveSessionState(Guid.NewGuid(), LivePhase.Active, false, ControlPhase.Off);
            media.Change(LiveKind.Screen, screen);
            var viewer = Assert.IsType<ScreenViewerWindow>(Assert.Single(window.OwnedWindows));
            Assert.True(viewer.CanMaximize && viewer.CanResize);
            viewer.Activate();
            var surface = viewer.FindControl<Border>("Surface")!;
            var img = viewer.FindControl<Image>("ScreenImage")!;
            var latest = Jpeg(160, 80);
            await Task.Run(() =>
            {
                shell.Live.ScreenFrame("morgan", screen.SessionId, Jpeg(64, 64));
                shell.Live.ScreenFrame("morgan", screen.SessionId, latest);
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new PixelSize(160, 80), Assert.IsType<Bitmap>(img.Source).PixelSize);
            var center = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), viewer)!.Value;
            var letterbox = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, 1), viewer)!.Value;
            void Stroke(PhysicalKey key)
            {
                viewer.KeyPressQwerty(key, RawInputModifiers.None);
                viewer.KeyReleaseQwerty(key, RawInputModifiers.None);
            }
            void Tap(Point p)
            {
                viewer.MouseMove(p);
                viewer.MouseDown(p, MouseButton.Left);
                viewer.MouseUp(p, MouseButton.Left);
            }
            Tap(center);
            Stroke(PhysicalKey.A);
            Assert.Empty(media.Inputs);
            Click(viewer, Button(viewer, "Request control"));
            Assert.Equal(ControlPhase.Requested, media.State("morgan", LiveKind.Screen).Control);
            Tap(center);
            Stroke(PhysicalKey.A);
            Assert.Empty(media.Inputs);
            media.Change(LiveKind.Screen, screen with { Control = ControlPhase.Granted });
            Tap(letterbox);
            Assert.Empty(media.Inputs);
            Tap(center);
            var down = Assert.Single(media.Inputs, i => i.Kind == RemoteInputKind.LeftDown);
            Assert.InRange(down.X, .495, .505);
            Assert.InRange(down.Y, .495, .505);
            Assert.Contains(media.Inputs, i => i.Kind == RemoteInputKind.LeftUp);
            viewer.MouseWheel(center, new Vector(0, -1), RawInputModifiers.None);
            Assert.Contains(media.Inputs, i => i.Kind == RemoteInputKind.Wheel && i.Value == -120);
            viewer.MouseDown(center, MouseButton.Right);
            viewer.MouseMove(letterbox);
            viewer.MouseUp(letterbox, MouseButton.Right);
            Assert.Contains(media.Inputs, i => i.Kind == RemoteInputKind.RightDown);
            Assert.Equal(RemoteInputKind.Reset, media.Inputs.Last().Kind);
            Stroke(PhysicalKey.A);
            Assert.Contains(new(RemoteInputKind.KeyDown, Value: (int)PhysicalKey.A), media.Inputs);
            Assert.Contains(new(RemoteInputKind.KeyUp, Value: (int)PhysicalKey.A), media.Inputs);
            viewer.KeyPressQwerty(PhysicalKey.ShiftLeft, RawInputModifiers.Shift);
            Assert.True(Button(viewer, "Release control").Focus());
            Assert.Equal(RemoteInputKind.Reset, media.Inputs.Last().Kind);
            var count = media.Inputs.Count;
            Stroke(PhysicalKey.B);
            Assert.Equal(count, media.Inputs.Count);
            Tap(center);
            Stroke(PhysicalKey.Escape);
            Assert.DoesNotContain(media.Inputs, i => i.Value == (int)PhysicalKey.Escape &&
                i.Kind is RemoteInputKind.KeyUp or RemoteInputKind.KeyDown);
            Assert.Equal(ControlPhase.Off, media.State("morgan", LiveKind.Screen).Control);
            Assert.True(viewer.IsVisible);

            var oldStop = Assert.Single(shell.Live.Activities).StopCommand;
            var replacement = screen with { SessionId = Guid.NewGuid() };
            // Simulate a replacement on the worker thread before its posted UI notification runs.
            media.Change(LiveKind.Screen, replacement, notify: false);
            viewer.Close();
            shell.Live.Refresh("morgan");
            oldStop.Execute(null);
            Assert.False(viewer.IsVisible);
            Assert.Null(img.Source);
            Assert.Equal(replacement, media.State("morgan", LiveKind.Screen));
            var current = Assert.IsType<ScreenViewerWindow>(Assert.Single(window.OwnedWindows));
            shell.Live.ScreenFrame("morgan", screen.SessionId, latest);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(current.FindControl<Image>("ScreenImage")!.Source);
            current.Close();
            Assert.Equal(LivePhase.Idle, media.State("morgan", LiveKind.Screen).Phase);
        });

    [Fact]
    public void NormalizationExcludesBothLetterboxingAndPillarboxing()
    {
        Assert.Null(ScreenViewerWindow.Normalize(new(800, 600), new(1920, 1080), new(150, 70)));
        Assert.Equal(new Point(.25, 0), ScreenViewerWindow.Normalize(new(800, 600), new(1920, 1080), new(200, 75)));
        Assert.Null(ScreenViewerWindow.Normalize(new(800, 600), new(300, 600), new(249, 300)));
        Assert.Equal(new Point(.5, .5), ScreenViewerWindow.Normalize(new(800, 600), new(300, 600), new(400, 300)));
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.CadetBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 75);
        return data.ToArray();
    }

    private static async Task<LiveInviteDialog> WaitDialog(Window owner, CancellationToken ct)
    {
        while (owner.OwnedWindows.OfType<LiveInviteDialog>().FirstOrDefault() is not { IsVisible: true })
            await Task.Delay(10, ct);
        return Assert.IsType<LiveInviteDialog>(Assert.Single(owner.OwnedWindows));
    }

    private static Button Button(Visual root, string caption)
    {
        Dispatcher.UIThread.RunJobs();
        (root as Control)?.UpdateLayout();
        return root.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, caption));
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

    private static async Task InWindow(Func<ChatAppService, MainWindowViewModel, MainWindow, Media, CancellationToken, Task> test)
    {
        using var ui = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var directory = Directory.CreateTempSubdirectory("SimpleChatLiveUI-");
        var db = Path.Combine(directory.FullName, "chat.db");
        try
        {
            await ui.Dispatch(async () =>
            {
                await using var app = new ChatAppService(db, false, false, null, new HeadlessVoicePlatform());
                app.Peers.Upsert(new KnownPeer { PeerId = "morgan", DisplayName = "Morgan" });
                var media = new Media();
                var shell = new MainWindowViewModel(app, (_, _) => Task.CompletedTask, media);
                media.Changed = () => shell.Live.Refresh("morgan");
                var window = new MainWindow { DataContext = shell };
                shell.AttachWindow(window);
                window.Show();
                try
                {
                    using var frame = window.CaptureRenderedFrame();
                    await test(app, shell, window, media, timeout.Token);
                }
                finally { if (window.IsVisible) window.Close(); }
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

    private sealed class Media : ILiveMediaActions
    {
        private readonly Dictionary<LiveKind, LiveSessionState> _states = [];
        public readonly List<RemoteInput> Inputs = [];
        public Action Changed = null!;
        public bool Supported;
        public bool Available(string peer) => Supported && peer == "morgan";
        public LiveSessionState State(string peer, LiveKind kind) =>
            _states.GetValueOrDefault(kind) ?? new(Guid.Empty, LivePhase.Idle, false, ControlPhase.Off);
        public void Change(LiveKind kind, LiveSessionState state, bool notify = true)
        {
            _states[kind] = state;
            if (notify) Changed();
        }
        public Task StartAsync(string peer, LiveKind kind)
        {
            Change(kind, new(Guid.NewGuid(), LivePhase.Outgoing, true, ControlPhase.Off));
            return Task.CompletedTask;
        }
        public Task StopAsync(string peer, LiveKind kind, Guid session)
        {
            if (State(peer, kind).SessionId != session) return Task.CompletedTask;
            _states.Remove(kind);
            Changed();
            return Task.CompletedTask;
        }
        public Task RequestControlAsync(string peer, Guid session) => Control(peer, session, ControlPhase.Requested);
        public Task ReleaseControlAsync(string peer, Guid session) => Control(peer, session, ControlPhase.Off);
        private Task Control(string peer, Guid session, ControlPhase phase)
        {
            var state = State(peer, LiveKind.Screen);
            if (state.SessionId == session) Change(LiveKind.Screen, state with { Control = phase });
            return Task.CompletedTask;
        }
        public bool TrySendInput(string peer, Guid session, RemoteInput input) { Inputs.Add(input); return true; }
    }
}
