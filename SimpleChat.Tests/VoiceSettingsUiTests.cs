using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using SimpleChat.Services;
using SimpleChat.ViewModels;
using SimpleChat.Views;

namespace SimpleChat.Tests;

[Collection(nameof(HeadlessUiCollection))]
public class VoiceSettingsUiTests
{
    private static readonly VoiceEndpointList Devices = new(
        [new("mic", "USB microphone"), new("headset", "Headset microphone")],
        [new("monitor", "Display audio"), new("phones", "Headphones")], "headset", "monitor");

    [Fact]
    public Task BoundSelectorsPreserveMissingDevicesAndRollbackFailedSaves() =>
        InSettings(new Fake { Selection = new("mic", null) }, async (fake, vm, view, _, ct) =>
        {
            var input = view.FindControl<ComboBox>("InputSelector")!;
            var output = view.FindControl<ComboBox>("OutputSelector")!;
            Assert.Equal("USB microphone", input.SelectedItem!.ToString());
            Assert.Contains("Headset microphone", input.Items[0]!.ToString());
            Assert.Contains("Display audio", output.SelectedItem!.ToString());
            view.UpdateLayout();
            Assert.Contains(input.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "USB microphone");
            Assert.Contains(output.GetVisualDescendants().OfType<TextBlock>(),
                b => b.Text == "Windows default communications device — Display audio");
            Assert.Null(vm.SelectedOutput!.Id);

            var stale = vm.SelectedInput;
            fake.Devices = Devices with { Inputs = [Devices.Inputs[1]] };
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Contains("Unavailable — USB microphone", input.SelectedItem!.ToString());
            Assert.False(Button(view, "Test microphone").IsEffectivelyEnabled);
            await vm.SelectAsync(stale, input: true);
            await vm.SelectAsync(null, input: false);
            Assert.Equal(0, fake.Saves);

            output.SelectedIndex = 2;
            await Until(() => vm.CanChoose, ct);
            Assert.Equal(new("mic", "phones"), fake.Selection);
            Assert.Equal(1, fake.Saves);

            fake.Devices = Devices with { Inputs = [Devices.Inputs[1], Devices.Inputs[0]] };
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal("USB microphone", input.SelectedItem!.ToString());
            Assert.Equal("Headphones", output.SelectedItem!.ToString());
            Assert.True(Button(view, "Test microphone").IsEffectivelyEnabled);
            Assert.Equal(1, fake.Saves);

            fake.FailSave = true;
            input.SelectedIndex = 0;
            await Until(() => vm.CanChoose, ct);
            Assert.Contains("disk full", vm.DeviceStatus);
            Assert.Equal(new("mic", "phones"), fake.Selection);
            Assert.Equal("USB microphone", input.SelectedItem!.ToString());
            Assert.Same(vm.SelectedInput, input.SelectedItem);
            fake.FailSave = false;
            input.SelectedIndex = 0;
            await Until(() => vm.CanChoose, ct);
            Assert.Equal(new(null, "phones"), fake.Selection);
            Assert.Equal(3, fake.Saves);
            Assert.Empty(fake.Mics);
            Assert.Empty(fake.Speakers);
        });

    [Fact]
    public Task NavigationAndWindowCloseCancelTestsAndIgnoreLateProgress() =>
        InSettings(new Fake { Selection = new("mic", "phones") }, async (fake, vm, view, window, ct) =>
        {
            var micButton = Button(view, "Test microphone");
            micButton.Command!.Execute(null);
            var mic = Assert.Single(fake.Mics);
            Assert.Equal("mic", mic.Id);
            mic.Level.Report(.8);
            var bar = view.GetVisualDescendants().OfType<ProgressBar>().Single();
            Assert.Equal(.8, bar.Value);
            Assert.Equal(1, bar.Maximum);
            Assert.False(Button(view, "Play test tone").IsEffectivelyEnabled);

            window.Content = null;
            window.UpdateLayout();
            Assert.True(mic.Token.IsCancellationRequested);
            window.Content = view;
            window.UpdateLayout();
            await Until(() => vm.CanChoose, ct);
            Assert.Equal(2, fake.Enumerations);
            Assert.Equal(0, bar.Value);
            var speakerTest = vm.TestSpeakersCommand.ExecuteAsync(null);
            var speaker = Assert.Single(fake.Speakers);
            Assert.Equal("phones", speaker.Id);
            await Task.Run(() => mic.Level.Report(1), ct);
            mic.Done.SetException(new IOException("old run"));
            await vm.TestMicrophoneCommand.ExecutionTask!;
            Assert.Equal(0, bar.Value);
            Assert.Empty(vm.MicrophoneStatus);
            Assert.Contains("Playing", vm.SpeakerStatus);
            Assert.True(vm.Testing);

            window.Close();
            Assert.True(speaker.Token.IsCancellationRequested);
            speaker.Done.SetResult();
            await speakerTest;
            Assert.False(vm.Testing);
            Assert.Empty(vm.SpeakerStatus);
        });

    [Fact]
    public Task ReopeningDuringSaveReloadsTheCommittedChoice() =>
        InSettings(new Fake(), async (fake, vm, view, window, ct) =>
        {
            using var release = new ManualResetEventSlim();
            fake.BeforeSave = () => release.Wait(ct);
            var save = vm.SelectAsync(vm.Outputs.Last(), input: false);
            try
            {
                window.Content = null;
                window.UpdateLayout();
                window.Content = view;
                window.UpdateLayout();
                Assert.False(vm.CanChoose);
            }
            finally { release.Set(); }
            await save;
            await Until(() => vm.CanChoose, ct);
            Assert.Equal(2, fake.Enumerations);
            Assert.Equal("phones", vm.SelectedOutput!.Id);
            Assert.Equal(new(null, "phones"), fake.Selection);
            Assert.Equal(1, fake.Saves);
        });

    [Fact]
    public Task ReopeningDiscardsEnumerationThatFinishedAfterNavigation() =>
        InSettings(new Fake(), async (fake, vm, view, window, ct) =>
        {
            var oldList = new TaskCompletionSource<VoiceEndpointList>(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.NextList = oldList;
            var refresh = vm.RefreshCommand.ExecuteAsync(null);
            await Until(() => fake.Enumerations == 2, ct);
            var token = fake.LastEnumeration;
            window.Content = null;
            window.UpdateLayout();
            Assert.True(token.IsCancellationRequested);
            window.Content = view;
            window.UpdateLayout();
            await Until(() => vm.CanChoose, ct);
            oldList.SetResult(new([], [], null, null));
            await refresh;
            Assert.Contains("Headset microphone", vm.SelectedInput!.ToString());
            Assert.True(vm.CanTestMicrophone);
            Assert.True(vm.CanTestSpeakers);
            Assert.Equal(0, fake.Saves);
        });

    [Fact]
    public Task ExplicitTestsShowSignalSilenceErrorsAndStopFeedback() =>
        InSettings(new Fake(), async (fake, vm, view, _, ct) =>
        {
            var statuses = view.FindControl<Border>("VoiceCard")!.GetVisualDescendants().OfType<TextBlock>()
                .Where(b => AutomationProperties.GetLiveSetting(b) == AutomationLiveSetting.Polite).ToArray();
            Assert.Equal(3, statuses.Length);
            void ExpectOnly(string? text)
            {
                var visible = statuses.Where(b => b.IsEffectivelyVisible);
                if (text is null) Assert.Empty(visible);
                else Assert.Equal(text, Assert.Single(visible).Text);
            }
            ExpectOnly(null);
            foreach (var level in new[] { 0d, .0001, .7, 1.2 })
            {
                var test = vm.TestMicrophoneCommand.ExecuteAsync(null);
                var mic = fake.Mics.Last();
                ExpectOnly(vm.MicrophoneStatus);
                Assert.Null(mic.Id); // Use the communications default, not its current resolved ID.
                await Task.Run(() => mic.Level.Report(level), ct);
                mic.Done.SetResult();
                await test;
                Assert.Equal(Math.Clamp(level, 0, 1), vm.MicrophoneLevel);
                Assert.Contains(level < .01 ? "No clear microphone signal" : "signal detected", vm.MicrophoneStatus);
            }

            var speakers = vm.TestSpeakersCommand.ExecuteAsync(null);
            ExpectOnly(vm.SpeakerStatus);
            Assert.Empty(vm.MicrophoneStatus);
            Assert.Null(fake.Speakers.Last().Id);
            fake.Speakers.Last().Done.SetResult();
            await speakers;
            Assert.Contains("Test tone played", vm.SpeakerStatus);
            speakers = vm.TestSpeakersCommand.ExecuteAsync(null);
            fake.Speakers.Last().Done.SetException(new IOException("unplugged"));
            await speakers;
            Assert.Contains("unplugged", vm.SpeakerStatus);

            var denied = vm.TestMicrophoneCommand.ExecuteAsync(null);
            fake.Mics.Last().Done.SetException(new UnauthorizedAccessException("access denied"));
            await denied;
            Assert.Contains("access denied", vm.MicrophoneStatus);
            var stopped = vm.TestMicrophoneCommand.ExecuteAsync(null);
            Button(view, "Stop test").Command!.Execute(null);
            Assert.True(fake.Mics.Last().Token.IsCancellationRequested);
            fake.Mics.Last().Level.Report(.8);
            fake.Mics.Last().Done.SetResult();
            await stopped;
            Assert.Equal(0, vm.MicrophoneLevel);
            Assert.Empty(vm.MicrophoneStatus);
            Assert.Contains("stopped", vm.DeviceStatus);
            ExpectOnly(vm.DeviceStatus);
        });

    [Fact]
    public Task MissingHardwareAndEnumerationFailureAllowRetryWithoutChangingPreferences() =>
        InSettings(new Fake { Selection = new("missing", null), Devices = new([], [], null, null) },
            async (fake, vm, view, _, _) =>
            {
                Assert.Contains("No microphones or speakers", vm.DeviceStatus);
                Assert.Equal("Unavailable — missing", vm.SelectedInput!.ToString());
                Assert.False(Button(view, "Play test tone").IsEffectivelyEnabled);
                Assert.False(Button(view, "Test microphone").IsEffectivelyEnabled);
                fake.FailEnumeration = true;
                await vm.RefreshCommand.ExecuteAsync(null);
                Assert.Contains("endpoint service failed", vm.DeviceStatus);
                Assert.True(Button(view, "Refresh devices").IsEffectivelyEnabled);
                fake.FailEnumeration = false;
                fake.Devices = Devices;
                await vm.RefreshCommand.ExecuteAsync(null);
                Assert.Equal("missing", vm.SelectedInput.Id);
                Assert.True(vm.CanTestSpeakers);
                Assert.False(vm.CanTestMicrophone);
                await vm.SelectAsync(vm.Inputs[0], input: true);
                Assert.DoesNotContain(vm.Inputs, d => d.Id == "missing");
                Assert.True(vm.CanTestMicrophone);
                Assert.Equal(new(), fake.Selection);
                Assert.Equal(1, fake.Saves);

                fake.Devices = Devices with { DefaultInputId = null };
                await vm.RefreshCommand.ExecuteAsync(null);
                Assert.False(vm.CanTestMicrophone);
                Assert.Contains("none available", vm.SelectedInput!.Name);
                await vm.SelectAsync(vm.Inputs.Single(i => i.Id == "mic"), input: true);
                Assert.True(vm.CanTestMicrophone);
            });

    [Fact]
    public Task UnsupportedPlatformHidesEntireSectionAndNeverAccessesHardware() =>
        InSettings(new Fake { IsSupported = false }, async (fake, vm, view, _, _) =>
        {
            Assert.False(view.FindControl<Border>("VoiceCard")!.IsEffectivelyVisible);
            await vm.RefreshCommand.ExecuteAsync(null);
            await vm.TestMicrophoneCommand.ExecuteAsync(null);
            await vm.TestSpeakersCommand.ExecuteAsync(null);
            Assert.Equal(0, fake.Enumerations);
            Assert.Empty(fake.Mics);
            Assert.Empty(fake.Speakers);
        });

    private static Button Button(SettingsView view, string content) =>
        view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, content));

    private static async Task Until(Func<bool> ready, CancellationToken ct)
    {
        while (!ready()) await Task.Delay(5, ct);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task InSettings(Fake fake,
        Func<Fake, VoiceSettingsViewModel, SettingsView, Window, CancellationToken, Task> test)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(ChatWindowTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var directory = Directory.CreateTempSubdirectory("SimpleChatVoiceUI-");
        var path = Path.Combine(directory.FullName, "chat.db");
        try
        {
            await session.Dispatch(async () =>
            {
                await using var app = new ChatAppService(path, false, false, null, new HeadlessVoicePlatform());
                var settings = new SettingsViewModel(app, fake);
                settings.Refresh(); // Connection status updates must not touch audio hardware either.
                var view = new SettingsView { DataContext = settings };
                Assert.Equal(0, fake.Enumerations);
                var window = new Window { Content = view, Width = 700, Height = 800 };
                window.Show();
                try
                {
                    if (fake.IsSupported)
                    {
                        await Until(() => settings.Voice.CanChoose, timeout.Token);
                        Assert.True(view.FindControl<Border>("VoiceCard")!.IsEffectivelyVisible);
                        Assert.Equal(1, fake.Enumerations);
                    }
                    Assert.Empty(fake.Mics);
                    Assert.Empty(fake.Speakers);
                    Assert.Equal(0, fake.Saves);
                    await test(fake, settings.Voice, view, window, timeout.Token);
                }
                finally { if (window.IsVisible) window.Close(); }
                return true;
            }, timeout.Token);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={path}");
            SqliteConnection.ClearPool(pool);
            directory.Delete(true);
        }
    }

    private sealed class Fake : IVoiceSettings
    {
        public bool IsSupported { get; init; } = true;
        public VoiceSelection Selection { get; set; } = new();
        public VoiceEndpointList Devices = VoiceSettingsUiTests.Devices;
        public bool FailEnumeration, FailSave;
        public Action? BeforeSave;
        public int Enumerations, Saves;
        public TaskCompletionSource<VoiceEndpointList>? NextList;
        public CancellationToken LastEnumeration;
        public List<(string? Id, IProgress<double> Level, CancellationToken Token, TaskCompletionSource Done)> Mics = [];
        public List<(string? Id, CancellationToken Token, TaskCompletionSource Done)> Speakers = [];

        public Task SaveAsync(VoiceSelection selection) => Task.Run(() =>
        {
            Saves++;
            BeforeSave?.Invoke();
            if (FailSave) throw new IOException("disk full");
            Selection = selection;
        });

        public Task<VoiceEndpointList> EnumerateAsync(CancellationToken ct)
        {
            Enumerations++;
            LastEnumeration = ct;
            if (NextList is { } next)
            {
                NextList = null;
                return next.Task;
            }
            if (FailEnumeration) throw new IOException("endpoint service failed");
            return Task.FromResult(Devices);
        }

        public Task TestMicrophoneAsync(string? inputId, IProgress<double> level, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Mics.Add((inputId, level, ct, done));
            return done.Task;
        }

        public Task TestSpeakersAsync(string? outputId, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Speakers.Add((outputId, ct, done));
            return done.Task;
        }
    }
}
