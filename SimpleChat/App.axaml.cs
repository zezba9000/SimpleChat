using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using SimpleChat.Services;
using SimpleChat.ViewModels;

namespace SimpleChat;

public partial class App : Application, IAsyncDisposable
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
        }

        base.OnFrameworkInitializationCompleted();
    }

    public ValueTask DisposeAsync() => _appService?.DisposeAsync() ?? ValueTask.CompletedTask;
}
