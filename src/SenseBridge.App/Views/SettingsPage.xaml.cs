using System.Windows.Controls;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

public partial class SettingsPage : UserControl
{
    public SettingsPage(SettingsViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.AskOpenPath = filter =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog { Filter = filter, CheckFileExists = true };
            return dialog.ShowDialog(System.Windows.Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
    }
}
