using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleChat.Models;
using SimpleChat.Services;

namespace SimpleChat.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ChatAppService _app;
    private string _savedName = "";

    public SettingsViewModel(ChatAppService app) : this(app, app.VoiceSettings) { }

    internal SettingsViewModel(ChatAppService app, IVoiceSettings voice)
    {
        _app = app;
        Voice = new VoiceSettingsViewModel(voice);
        Refresh();
    }

    public VoiceSettingsViewModel Voice { get; }
    public string SystemName => DisplayNames.SystemName;

    [ObservableProperty]
    private string _displayedEndpoint = string.Empty;

    [ObservableProperty]
    private bool _showLocalEndpoint;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _displayName = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveDisplayNameCommand))]
    private string? _displayNameDraft = "";

    [ObservableProperty]
    private string _displayNameFeedback = "";

    [ObservableProperty]
    private string _localPeerId = string.Empty;

    partial void OnShowLocalEndpointChanged(bool value) => UpdateDisplayedEndpoint();

    public void Refresh()
    {
        UpdateDisplayedEndpoint();
        StatusMessage = _app.Connections.PortMapper.ErrorMessage is { } err
            ? $"{_app.Connections.PortMapper.StatusMessage}\nError: {err}"
            : (_app.Connections.PortMapper.StatusMessage ?? "Waiting for listener…");
        // Connection status refreshes must not replace what the user is typing.
        RefreshDisplayName(replaceDraft: !NameEdited && !SaveDisplayNameCommand.IsRunning);
        LocalPeerId = _app.Identity.PeerId;
    }

    private bool NameEdited => (DisplayNameDraft ?? "") != _savedName;

    private void RefreshDisplayName(bool replaceDraft)
    {
        DisplayName = _app.Identity.DisplayName;
        _savedName = _app.Identity.CustomDisplayName ?? "";
        if (replaceDraft) DisplayNameDraft = _savedName;
        SaveDisplayNameCommand.NotifyCanExecuteChanged();
    }

    partial void OnDisplayNameDraftChanged(string? value) =>
        DisplayNameFeedback = DisplayNames.ValidationError(value) ?? "";

    private bool CanSaveDisplayName() => NameEdited && DisplayNames.ValidationError(DisplayNameDraft) is null;

    [RelayCommand(CanExecute = nameof(CanSaveDisplayName))]
    private async Task SaveDisplayNameAsync()
    {
        if (!CanSaveDisplayName()) return;
        var submitted = DisplayNameDraft;
        try
        {
            await _app.SetDisplayNameAsync(submitted);
            bool stillShowingSubmitted = DisplayNameDraft == submitted;
            RefreshDisplayName(replaceDraft: stillShowingSubmitted);
            if (stillShowingSubmitted)
                DisplayNameFeedback = _savedName.Length == 0 ? "Computer name restored." : "Display name saved.";
        }
        catch (Exception ex)
        {
            if (DisplayNameDraft == submitted)
                DisplayNameFeedback = $"Couldn't save display name: {ex.Message}";
        }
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
