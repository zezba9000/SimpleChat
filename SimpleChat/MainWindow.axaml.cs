using Avalonia.Controls;
using SimpleChat.ViewModels;

namespace SimpleChat;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title += " v1.0.0";
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.AttachWindow(this);
        Opened += async (_, _) => await viewModel.InitializeAsync();
    }
}
