using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

public partial class ProfilesPage : UserControl
{
    private readonly ProfilesViewModel _vm;

    public ProfilesPage(ProfilesViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        vm.AskOpenPath = filter =>
        {
            var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
        vm.AskSavePath = (file, filter) =>
        {
            var dialog = new SaveFileDialog { FileName = file, Filter = filter, AddExtension = true };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
    }

    /// <summary>A card was checked: by click, keyboard or UI Automation.</summary>
    private void Card_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProfileCard card }) _vm.Selected = card;
    }
}
