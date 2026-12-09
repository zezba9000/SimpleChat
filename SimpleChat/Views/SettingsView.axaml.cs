using Avalonia.Controls;
using SimpleChat.ViewModels;

namespace SimpleChat.Views;

public partial class SettingsView : UserControl
{
    private Window? _window;
    private VoiceSettingsViewModel? _voice;

    public SettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window is not null) _window.Closed += OnWindowClosed;
            UpdateVoice();
        };
        DataContextChanged += (_, _) => UpdateVoice();
        DetachedFromVisualTree += (_, _) => Detach();
    }

    private void OnWindowClosed(object? sender, EventArgs e) => Detach();

    private void Detach()
    {
        if (_window is not null) _window.Closed -= OnWindowClosed;
        _window = null;
        UpdateVoice();
    }

    private void UpdateVoice()
    {
        var next = _window is null ? null : (DataContext as SettingsViewModel)?.Voice;
        if (_voice == next) return;
        _voice?.Close();
        _voice = next;
        if (next is not null) _ = next.OpenAsync();
    }

    private async void OnDeviceSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_voice is { } voice && sender is ComboBox { SelectedItem: VoiceDeviceChoice choice })
            await voice.SelectAsync(choice, sender == InputSelector);
    }
}
