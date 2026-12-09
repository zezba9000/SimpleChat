using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SimpleChat.Services;
using SimpleChat.ViewModels;

namespace SimpleChat;

public partial class App : Application
{
    private ChatAppService? _appService;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _appService = new ChatAppService();
            var vm = new MainWindowViewModel(_appService);
            desktop.MainWindow = new MainWindow(vm);
            desktop.ShutdownRequested += async (_, _) =>
            {
                if (_appService is not null)
                    await _appService.DisposeAsync();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
