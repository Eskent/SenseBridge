using System.Windows.Controls;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Settings;

namespace SenseBridge.App.Views;

public partial class HapticsPage : UserControl, ILivePage
{
    private readonly HapticsViewModel _vm;
    private double _last;

    public HapticsPage(HapticsViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    public void OnFrame(in LiveFrame frame)
    {
        // Meters at 30 fps: the host sends levels 10 times a second, the bars fall smoothly in between.
        if (frame.Seconds - _last < 1 / 30.0) return;
        _last = frame.Seconds;
        _vm.Render(frame.Session);
    }

    public void OnSessionChanged(IControllerView? session) => _vm.Render(session);

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
    }
}
