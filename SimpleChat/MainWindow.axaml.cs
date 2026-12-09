using Avalonia.Controls;
using SimpleChat.ViewModels;
using SimpleUpdate.Integrations;

namespace SimpleChat;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title += $" v{typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.AttachWindow(this);
        UpdateButton.Attach(this, Updates, "Restarting SimpleChat closes active chats, calls, screen shares, and file transfers. Finish any transfers and save unsent drafts before installing.");
        Opened += async (_, _) => await viewModel.InitializeAsync();
    }
}
