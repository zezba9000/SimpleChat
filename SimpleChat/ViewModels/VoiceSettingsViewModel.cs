using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

public sealed class VoiceDeviceChoice(string? id, string name, bool available)
{
    public string? Id { get; } = id;
    public string Name { get; } = name;
    public bool Available { get; } = available;
    public override string ToString() => Available || Id is null ? Name : $"Unavailable — {Name}";
}

public sealed partial class VoiceSettingsViewModel : ViewModelBase
{
    private readonly IVoiceSettings _service;
    private CancellationTokenSource? _operation;
    private Task _pendingSave = Task.CompletedTask;
    private bool _open, _saving, _loaded;
    private VoiceSelection _selection = new();
    private VoiceEndpointList _devices = new([], [], null, null);

    internal VoiceSettingsViewModel(IVoiceSettings service) => _service = service;

    public bool IsSupported => _service.IsSupported;
    public bool CanRefresh => _open && _operation is null && !_saving;
    public bool CanChoose => CanRefresh && _loaded;
    public bool CanTestMicrophone => CanChoose && SelectedInput?.Available == true;
    public bool CanTestSpeakers => CanChoose && SelectedOutput?.Available == true;

    [ObservableProperty] private IReadOnlyList<VoiceDeviceChoice> _inputs = [];
    [ObservableProperty] private IReadOnlyList<VoiceDeviceChoice> _outputs = [];
    [ObservableProperty] private VoiceDeviceChoice? _selectedInput;
    [ObservableProperty] private VoiceDeviceChoice? _selectedOutput;
    [ObservableProperty] private string _deviceStatus = "";
    [ObservableProperty] private string _microphoneStatus = "";
    [ObservableProperty] private string _speakerStatus = "";
    [ObservableProperty] private double _microphoneLevel;
    [ObservableProperty] private bool _testing;

    internal Task OpenAsync()
    {
        if (_open || !IsSupported) return Task.CompletedTask;
        _open = true;
        return RefreshAsync();
    }

    internal void Close()
    {
        _open = _loaded = false;
        var old = _operation;
        _operation = null; // Ignore late completions and progress, including after another opening.
        old?.Cancel();
        Testing = false;
        ClearDiagnostics();
        UpdateControls();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!_open || _operation is not null) return;
        using var run = _operation = new();
        _loaded = false;
        ClearDiagnostics();
        DeviceStatus = "Looking for voice devices…";
        UpdateControls();
        try
        {
            // A save already requested on the previous visit must finish before reloading.
            await _pendingSave;
            run.Token.ThrowIfCancellationRequested();
            var selection = await Task.Run(() => _service.Selection, run.Token);
            if (_operation != run) return;
            _selection = selection;
            _loaded = true;
            var list = await _service.EnumerateAsync(run.Token);
            if (_operation != run) return;
            SetChoices(list);
            DeviceStatus = (list.Inputs.Count, list.Outputs.Count) switch
            {
                (0, 0) => "No microphones or speakers found. Connect a device and refresh.",
                (0, _) => "No microphones found. Connect a microphone and refresh.",
                (_, 0) => "No speakers found. Connect an output device and refresh.",
                _ => ""
            };
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_operation != run) return;
            SetChoices(new([], [], null, null));
            DeviceStatus = $"Couldn't load voice devices: {ex.Message} Try refreshing.";
        }
        finally { Finish(run); }
    }

    private void SetChoices(VoiceEndpointList list)
    {
        static IReadOnlyList<VoiceDeviceChoice> Make(IReadOnlyList<VoiceEndpoint> devices, string? defaultId,
            string? saved, VoiceDeviceChoice? previous)
        {
            var defaultName = devices.FirstOrDefault(e => e.Id == defaultId)?.Name;
            var options = new List<VoiceDeviceChoice>
            {
                new(null, defaultName is null ? "Windows default communications device — none available" :
                    $"Windows default communications device — {defaultName}", defaultName is not null)
            };
            options.AddRange(devices.Select(d => new VoiceDeviceChoice(d.Id, d.Name, true)));
            if (saved is not null && options.All(d => d.Id != saved))
                options.Add(new(saved, previous?.Id == saved ? previous.Name : saved, false));
            return options;
        }
        _devices = list;
        Inputs = Make(list.Inputs, list.DefaultInputId, _selection.InputId, SelectedInput);
        Outputs = Make(list.Outputs, list.DefaultOutputId, _selection.OutputId, SelectedOutput);
        SelectSavedChoices();
    }

    private void SelectSavedChoices()
    {
        SelectedInput = Inputs.Single(d => d.Id == _selection.InputId);
        SelectedOutput = Outputs.Single(d => d.Id == _selection.OutputId);
    }

    internal Task SelectAsync(VoiceDeviceChoice? choice, bool input)
    {
        // A ComboBox can deselect or raise SelectionChanged while replacing its ItemsSource.
        // Only accept a choice from this snapshot while the controls are actually interactive.
        if (!CanChoose || choice is null || !(input ? Inputs : Outputs).Contains(choice) ||
            (input ? _selection.InputId : _selection.OutputId) == choice.Id)
            return Task.CompletedTask;

        return _pendingSave = SaveAsync(choice, input);
    }

    private async Task SaveAsync(VoiceDeviceChoice choice, bool input)
    {
        _saving = true;
        UpdateControls();
        ClearDiagnostics();
        bool replacingMissing = (input ? SelectedInput : SelectedOutput) is { Id: not null, Available: false };
        var next = input ? _selection with { InputId = choice.Id } : _selection with { OutputId = choice.Id };
        if (input) SelectedInput = choice; else SelectedOutput = choice;
        DeviceStatus = "Saving voice devices…";
        try
        {
            await _service.SaveAsync(next);
            _selection = next;
            // Once the user replaces a missing device, it is no longer a saved choice.
            if (replacingMissing) SetChoices(_devices);
            if (_open && _operation is null) DeviceStatus = "Voice devices saved.";
        }
        catch (Exception ex)
        {
            SelectSavedChoices();
            if (_open) DeviceStatus = $"Couldn't save voice devices: {ex.Message}";
        }
        finally
        {
            _saving = false;
            UpdateControls();
        }
    }

    [RelayCommand]
    private Task TestMicrophoneAsync() => TestAsync(microphone: true);

    [RelayCommand]
    private Task TestSpeakersAsync() => TestAsync(microphone: false);

    private async Task TestAsync(bool microphone)
    {
        if (!(microphone ? CanTestMicrophone : CanTestSpeakers)) return;
        using var run = _operation = new();
        Testing = true;
        ClearDiagnostics();
        DeviceStatus = "";
        UpdateControls();
        try
        {
            if (microphone)
            {
                MicrophoneStatus = "Listening locally. Speak into your microphone…";
                var meter = new LevelMeter(level =>
                {
                    if (_operation == run && !run.IsCancellationRequested) MicrophoneLevel = level;
                });
                await _service.TestMicrophoneAsync(_selection.InputId, meter, run.Token);
                if (_operation != run || run.IsCancellationRequested) return;
                MicrophoneLevel = meter.Peak;
                MicrophoneStatus = meter.Peak < 0.01
                    ? "No clear microphone signal. Check the selected input, mute, and volume."
                    : $"Microphone signal detected (peak {meter.Peak:P0}).";
            }
            else
            {
                SpeakerStatus = "Playing a local test tone…";
                await _service.TestSpeakersAsync(_selection.OutputId, run.Token);
                if (_operation == run && !run.IsCancellationRequested)
                    SpeakerStatus = "Test tone played. If you didn't hear it, check the selected output and volume.";
            }
        }
        catch (Exception ex)
        {
            if (_operation == run && !run.IsCancellationRequested)
            {
                if (microphone) MicrophoneStatus = $"Microphone test failed: {ex.Message}";
                else SpeakerStatus = $"Speaker test failed: {ex.Message}";
            }
        }
        finally { Finish(run); }
    }

    [RelayCommand]
    private void StopTest()
    {
        if (!Testing || _operation is not { } run) return;
        run.Cancel();
        ClearDiagnostics();
        DeviceStatus = "Local voice test stopped.";
    }

    private void Finish(CancellationTokenSource run)
    {
        if (_operation != run) return;
        _operation = null;
        Testing = false;
        UpdateControls();
    }

    private void ClearDiagnostics()
    {
        MicrophoneStatus = SpeakerStatus = "";
        MicrophoneLevel = 0;
    }

    private void UpdateControls()
    {
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanChoose));
        OnPropertyChanged(nameof(CanTestMicrophone));
        OnPropertyChanged(nameof(CanTestSpeakers));
    }

    private sealed class LevelMeter(Action<double> display) : IProgress<double>
    {
        private readonly object _gate = new();
        private double _peak;
        public double Peak { get { lock (_gate) return _peak; } }

        public void Report(double level)
        {
            if (!double.IsFinite(level)) return;
            level = Math.Clamp(level, 0, 1);
            // Capture the peak on the audio thread; a posted UI update may arrive after the test ends.
            lock (_gate) _peak = Math.Max(_peak, level);
            if (Dispatcher.UIThread.CheckAccess()) display(level);
            else Dispatcher.UIThread.Post(() => display(level));
        }
    }
}
