using System.Windows;
using System.Windows.Controls;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

public partial class ComingSoonPage : UserControl
{
    private readonly ShellViewModel _shell;

    public ComingSoonPage(NavItem item, ShellViewModel shell)
    {
        _shell = shell;
        InitializeComponent();
        DataContext = item;
    }

    private void Home_Click(object sender, RoutedEventArgs e) => _shell.Navigate("home");
}
