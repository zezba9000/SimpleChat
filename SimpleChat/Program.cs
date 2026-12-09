using Avalonia;
using System;

namespace SimpleChat;

class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (SimpleUpdate.AppUpdater.RunHelper(args)) return;
        var builder = BuildAvaloniaApp();
        try
        {
            builder.StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            // The last window has closed. Release the listener and mapping before
            // exit, without depending on a dispatcher that is no longer running.
            if (builder.Instance is App app)
                Task.Run(async () => await app.DisposeAsync()).GetAwaiter().GetResult();
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
