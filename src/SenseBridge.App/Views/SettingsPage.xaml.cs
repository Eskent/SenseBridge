using System.Windows.Controls;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

public partial class SettingsPage : UserControl
{
    public SettingsPage(SettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
