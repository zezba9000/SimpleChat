using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ChatAppService _app;

    public SettingsViewModel(ChatAppService app) : this(app, app.VoiceSettings) { }

    internal SettingsViewModel(ChatAppService app, IVoiceSettings voice)
    {
        _app = app;
        Voice = new VoiceSettingsViewModel(voice);
        Refresh();
    }

    public VoiceSettingsViewModel Voice { get; }

    [ObservableProperty]
    private string _displayedEndpoint = string.Empty;

    [ObservableProperty]
    private bool _showLocalEndpoint;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _localPeerId = string.Empty;

    partial void OnShowLocalEndpointChanged(bool value) => UpdateDisplayedEndpoint();

    public void Refresh()
    {
        UpdateDisplayedEndpoint();
        StatusMessage = _app.Connections.PortMapper.ErrorMessage is { } err
            ? $"{_app.Connections.PortMapper.StatusMessage}\nError: {err}"
            : (_app.Connections.PortMapper.StatusMessage ?? "Waiting for listener…");
        DisplayName = _app.Identity.DisplayName;
        LocalPeerId = _app.Identity.PeerId;
    }

    private void UpdateDisplayedEndpoint()
    {
        if (ShowLocalEndpoint)
        {
            DisplayedEndpoint = _app.Connections.LocalEndpoint
                                ?? (_app.Connections.LocalPort > 0
                                    ? $"127.0.0.1:{_app.Connections.LocalPort}"
                                    : "Starting…");
            return;
        }

        DisplayedEndpoint = _app.Connections.ExternalEndpoint
                            ?? _app.Connections.ShareEndpoint
                            ?? (_app.Connections.LocalPort > 0
                                ? $"127.0.0.1:{_app.Connections.LocalPort}"
                                : "Starting…");
    }

    [RelayCommand]
    private async Task CopyEndpointAsync()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(DisplayedEndpoint);
        }
    }
}
