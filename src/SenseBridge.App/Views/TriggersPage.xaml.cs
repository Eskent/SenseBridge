using System.Windows.Controls;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Settings;

namespace SenseBridge.App.Views;

public partial class TriggersPage : UserControl, ILivePage
{
    private readonly TriggersViewModel _vm;

    public TriggersPage(TriggersViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    public void OnFrame(in LiveFrame frame)
    {
        if (frame.StateChanged) _vm.Render(frame.State.L2, frame.State.R2);
    }

    public void OnSessionChanged(IControllerView? session)
    {
        if (session is null) _vm.Render(0, 0);
    }

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
    }
}
