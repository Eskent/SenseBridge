using System.Windows;
using System.Windows.Controls;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Protocol;
using SenseBridge.Settings;
using SenseBridge.Theming;

namespace SenseBridge.App.Views;

public partial class LabPage : UserControl, ILivePage
{
    private readonly LabViewModel _vm;
    private readonly ShellViewModel _shell;
    private readonly LightbarBrushes _lightbar = new();
    private double _lastText, _lastRate;

    public LabPage(LabViewModel vm, ShellViewModel shell)
    {
        _vm = vm;
        _shell = shell;
        InitializeComponent();
        DataContext = vm;
        LightbarPreview.Content = _lightbar;
        vm.RateSampled += () => RateLine.SetData(vm.RateHistory);
        vm.AskSaveText = name =>
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = name, Filter = "Text (*.txt)|*.txt", AddExtension = true };
            return dialog.ShowDialog(System.Windows.Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
        Pad.Clear();
    }

    public void OnFrame(in LiveFrame frame)
    {
        if (frame.Session is null) return;
        var st = frame.State;
        var o = frame.Output;
        if (frame.StateChanged || frame.OutputChanged || Pad.IsAnimating)
            Pad.Update(st, o, frame.Session.Kind == ControllerKind.DualSenseEdge);
        if (frame.StateChanged)
        {
            Motion.Update(st);
            Touch.Update(st);
            _vm.FeedCheck(st);
        }
        if (frame.OutputChanged)
        {
            _lightbar.Set(new Rgb(o.LightbarR, o.LightbarG, o.LightbarB));
            MotorLeftBar.Width = MotorLeftTrack.ActualWidth * o.RumbleLeft / 255.0;
            MotorRightBar.Width = MotorRightTrack.ActualWidth * o.RumbleRight / 255.0;
        }
        if (frame.Seconds - _lastText >= 0.1)
        {
            _lastText = frame.Seconds;
            _vm.UpdateText(st, o);
        }
        if (frame.Seconds - _lastRate >= 0.5)
        {
            _lastRate = frame.Seconds;
            _vm.SampleRate();
        }
    }

    public void OnSessionChanged(IControllerView? session)
    {
        if (session is null) Pad.Clear();
    }

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
        Pad.BodyColor = appearance.BodyColor;
        Pad.ReduceMotion = reduceMotion;
        Pad.GyroTilt = appearance.GyroTilt;
    }

    private void OpenLighting_Click(object sender, RoutedEventArgs e) => _shell.Navigate("lighting");
}
