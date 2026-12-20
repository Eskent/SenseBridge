using System.Windows;
using System.Windows.Controls;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Protocol;
using SenseBridge.Settings;

namespace SenseBridge.App.Views;

public partial class LightingPage : UserControl, ILivePage
{
    private readonly LightingViewModel _vm;
    private double _lastPreview;

    public LightingPage(LightingViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        Pad.Clear();
    }

    public void OnFrame(in LiveFrame frame)
    {
        // Previews (tiles, strip, LEDs) at 30 fps; the drawing follows the real controller.
        if (frame.Seconds - _lastPreview >= 1 / 30.0)
        {
            _lastPreview = frame.Seconds;
            _vm.Render(frame.Seconds, frame.State, tiles: true);
        }
        if (frame.Session is not null && (frame.StateChanged || frame.OutputChanged || Pad.IsAnimating))
            Pad.Update(frame.State, frame.Output, frame.Session.Kind == ControllerKind.DualSenseEdge);
    }

    public void OnSessionChanged(IControllerView? session)
    {
        NoController.Visibility = session is null ? Visibility.Visible : Visibility.Collapsed;
        if (session is null) Pad.Clear();
    }

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
        Pad.BodyColor = appearance.BodyColor;
        Pad.ReduceMotion = reduceMotion;
        Pad.GyroTilt = appearance.GyroTilt;
    }

    /// <summary>Applies a scene when its tile gets checked: by click, keyboard or UI Automation.</summary>
    private void Scene_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SceneItem scene }) _vm.ApplySceneCommand.Execute(scene);
    }
}
