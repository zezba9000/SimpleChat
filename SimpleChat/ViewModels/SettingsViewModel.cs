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

    public SettingsViewModel(ChatAppService app)
    {
        _app = app;
        Refresh();
    }

    [ObservableProperty]
    private string _externalEndpoint = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    private string _localPeerId = string.Empty;

    public void Refresh()
    {
        ExternalEndpoint = _app.Connections.ShareEndpoint
                           ?? (_app.Connections.LocalPort > 0
                               ? $"127.0.0.1:{_app.Connections.LocalPort}"
                               : "Starting…");
        StatusMessage = _app.Connections.PortMapper.ErrorMessage is { } err
            ? $"{_app.Connections.PortMapper.StatusMessage}\nError: {err}"
            : (_app.Connections.PortMapper.StatusMessage ?? "Waiting for listener…");
        DisplayName = _app.Identity.DisplayName;
        LocalPeerId = _app.Identity.PeerId;
    }

    [RelayCommand]
    private async Task CopyEndpointAsync()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(ExternalEndpoint);
        }
    }
}
