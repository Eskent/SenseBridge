using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SenseBridge.App.Localization;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Protocol;
using SenseBridge.Settings;

namespace SenseBridge.App.Views;

public partial class HomePage : UserControl, ILivePage
{
    private readonly HomeViewModel _vm;
    private double _lastTiles;
    private double _lastText;

    public HomePage(HomeViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        EmptyPad.Clear();
    }

    public void OnFrame(in LiveFrame frame)
    {
        // Scene tiles animate at 30 fps; the controller drawing follows every new state.
        if (frame.Seconds - _lastTiles >= 1 / 30.0)
        {
            _lastTiles = frame.Seconds;
            _vm.Lighting.Render(frame.Seconds, frame.State, tiles: true);
        }
        if (frame.Session is null) return;
        if (frame.StateChanged || frame.OutputChanged || Pad.IsAnimating)
            Pad.Update(frame.State, frame.Output, frame.Session.Kind == ControllerKind.DualSenseEdge);
        if (frame.Seconds - _lastText >= 0.5)
        {
            _lastText = frame.Seconds;
            RateText.Text = "· " + frame.Session.Stats.Input.Hz.ToString("0", CultureInfo.InvariantCulture) + " " + Loc.T("Lab.Hz");
        }
    }

    public void OnSessionChanged(IControllerView? session)
    {
        if (session is null) Pad.Clear();
    }

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
        foreach (var pad in new[] { Pad, EmptyPad })
        {
            pad.BodyColor = appearance.BodyColor;
            pad.ReduceMotion = reduceMotion;
            pad.GyroTilt = appearance.GyroTilt;
        }
    }

    private void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });

    /// <summary>Applies a scene when its tile gets checked: by click, keyboard or UI Automation.</summary>
    private void Scene_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SceneItem scene }) _vm.Lighting.ApplySceneCommand.Execute(scene);
    }
}
