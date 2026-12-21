using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Mapping;
using SenseBridge.Protocol;
using SenseBridge.Settings;

namespace SenseBridge.App.Views;

public partial class MappingPage : UserControl, ILivePage
{
    private const float StickPick = 0.7f;
    private const byte TriggerPick = 160;

    private readonly MappingViewModel _vm;
    private readonly List<string> _heldModifiers = [];
    private ControllerState _last;
    private bool _hasLast;

    public MappingPage(MappingViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        Pad.Clear();
        Pad.ControlClicked += vm.SelectControl;
        vm.PropertyChanged += OnViewModelChanged;
        Unloaded += (_, _) => vm.FlushPending();
        Sync();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MappingViewModel.Selected):
            case nameof(MappingViewModel.ChangedKeys):
            case nameof(MappingViewModel.StickPreview):
            case nameof(MappingViewModel.TriggerPreview):
                Sync();
                break;
            case nameof(MappingViewModel.Capturing) when _vm.Capturing:
                _heldModifiers.Clear();
                KeyBox.Focus();
                break;
            case nameof(MappingViewModel.Recording) when _vm.Recording:
                // Keys go to the record button while recording.
                Dispatcher.BeginInvoke(() => RecordButton.Focus());
                break;
        }
    }

    private void Sync()
    {
        Pad.SelectedControl = _vm.Selected?.Key;
        Pad.MarkedControls = _vm.ChangedKeys;
        StickField.Mapping = _vm.StickPreview;
        Curve.Mapping = _vm.StickPreview;
        TriggerTravel.Mapping = _vm.TriggerPreview;
        if (_hasLast) Preview(_last);
    }

    public void OnFrame(in LiveFrame frame)
    {
        if (frame.Session is null) return;
        if (frame.StateChanged || frame.OutputChanged || Pad.IsAnimating)
            Pad.Update(frame.State, frame.Output, frame.Session.Kind == ControllerKind.DualSenseEdge);
        if (!frame.StateChanged) return;
        var s = frame.State;
        // A demo replays presses on its own: picking by press would make the page jump around.
        if (_hasLast && !_vm.Capturing && !frame.Session.IsSimulated) PickPressed(s);
        _last = s;
        _hasLast = true;
        Preview(s);
        _vm.ShowGyro(s);
    }

    /// <summary>Pressing a control on the controller selects it here: the quickest way to find a button.</summary>
    private void PickPressed(in ControllerState s)
    {
        var pressed = s.Buttons & ~_last.Buttons & ~(Buttons.L2 | Buttons.R2);
        if (pressed != Buttons.None)
        {
            foreach (var b in CompiledProfile.Controls)
            {
                if ((pressed & b) == 0) continue;
                _vm.SelectControl(b.ToString());
                return;
            }
        }
        if (s.L2 >= TriggerPick && _last.L2 < TriggerPick) _vm.SelectControl(nameof(Buttons.L2));
        else if (s.R2 >= TriggerPick && _last.R2 < TriggerPick) _vm.SelectControl(nameof(Buttons.R2));
        else if (Travel(s.LeftX, s.LeftY) >= StickPick && Travel(_last.LeftX, _last.LeftY) < StickPick) _vm.SelectControl("LeftStick");
        else if (Travel(s.RightX, s.RightY) >= StickPick && Travel(_last.RightX, _last.RightY) < StickPick) _vm.SelectControl("RightStick");
    }

    private void Preview(in ControllerState s)
    {
        switch (_vm.Selected?.Key)
        {
            case "LeftStick":
                StickField.SetInput(s.LeftX, s.LeftY);
                Curve.SetTravel(Travel(s.LeftX, s.LeftY));
                break;
            case "RightStick":
                StickField.SetInput(s.RightX, s.RightY);
                Curve.SetTravel(Travel(s.RightX, s.RightY));
                break;
            case nameof(Buttons.L2):
                TriggerTravel.SetInput(s.L2);
                break;
            case nameof(Buttons.R2):
                TriggerTravel.SetInput(s.R2);
                break;
        }
    }

    private static float Travel(byte x, byte y)
    {
        var fx = StickMath.Normalize(x);
        var fy = StickMath.Normalize(y);
        return MathF.Min(1, MathF.Sqrt(fx * fx + fy * fy));
    }

    public void OnSessionChanged(IControllerView? session)
    {
        NoController.Visibility = session is null ? Visibility.Visible : Visibility.Collapsed;
        _hasLast = false;
        if (session is null) Pad.Clear();
    }

    public void ApplyAppearance(AppearanceSettings appearance, bool reduceMotion)
    {
        Pad.BodyColor = appearance.BodyColor;
        Pad.ReduceMotion = reduceMotion;
        Pad.GyroTilt = appearance.GyroTilt;
    }

    // ── Key capture: click the box (or Enter/Space on it), then press a key or a combination ──

    private void KeyBox_Click(object sender, MouseButtonEventArgs e)
    {
        _vm.StartCaptureCommand.Execute(null);
        KeyBox.Focus();
    }

    private void KeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_vm.Capturing)
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                _vm.StartCaptureCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }
        // Everything goes to the capture, Tab and Alt included.
        e.Handled = true;
        if (e.IsRepeat || NameOf(e) is not { } name) return;
        if (KeyCatalog.ModifierRank(name) < 4)
        {
            if (!_heldModifiers.Contains(name)) _heldModifiers.Add(name);
            return;
        }
        _vm.SetKeys([.. _heldModifiers, name]);
        _heldModifiers.Clear();
    }

    private void KeyBox_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_vm.Capturing) return;
        e.Handled = true;
        // A modifier pressed and let go on its own is the key (Shift to run, for example).
        if (NameOf(e) is { } name && _heldModifiers.Contains(name))
        {
            _vm.SetKeys([.. _heldModifiers]);
            _heldModifiers.Clear();
        }
    }

    private void KeyBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _heldModifiers.Clear();
        _vm.Capturing = false;
    }

    private static string? NameOf(KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        return KeyCatalog.NameOf(KeyInterop.VirtualKeyFromKey(key));
    }

    private void AddKeyBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddKeyBox.SelectedItem is not Choice<string> key) return;
        _vm.AddKeyCommand.Execute(key);
        AddKeyBox.SelectedItem = null;
    }

    // ── Macros: recording keys on the record button, and the "add a step" lists ──

    private void Record_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_vm.Recording) return;
        e.Handled = true;
        if (!e.IsRepeat && NameOf(e) is { } name) _vm.RecordKey(name, true, Environment.TickCount64);
    }

    private void Record_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_vm.Recording) return;
        e.Handled = true;
        if (NameOf(e) is { } name) _vm.RecordKey(name, false, Environment.TickCount64);
    }

    private void AddPadBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddPadBox.SelectedItem is not Choice<Buttons> button) return;
        _vm.AddPadPressCommand.Execute(button);
        AddPadBox.SelectedItem = null;
    }

    private void AddClickBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddClickBox.SelectedItem is not Choice<SenseBridge.Profiles.MouseAction> mouse) return;
        _vm.AddClickCommand.Execute(mouse);
        AddClickBox.SelectedItem = null;
    }

    private void AddKeyStepBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AddKeyStepBox.SelectedItem is not Choice<string> key) return;
        _vm.AddKeyPressCommand.Execute(key);
        AddKeyStepBox.SelectedItem = null;
    }
}
