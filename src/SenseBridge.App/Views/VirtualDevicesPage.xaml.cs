using System.Windows.Controls;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

public partial class VirtualDevicesPage : UserControl
{
    public VirtualDevicesPage(VirtualDevicesViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }
}
