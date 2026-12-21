using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using SenseBridge.App.ViewModels;
using SenseBridge.Devices;
using SenseBridge.Protocol;
using SenseBridge.Settings;

namespace SenseBridge.App.Services;

/// <summary>
/// The controller drives the window (SPEC §8.10) while gamepad control is on and the window is in front: the D-pad or
/// the left stick moves between controls (up and down in Tab order, left and right like the arrow keys, so chips,
/// sliders and cards behave as with a keyboard), ✕ presses, ○ closes an open list or goes back, L1/R1 switch pages and
/// the right stick scrolls. Each step can tick the controller's motor lightly. The host pauses keys and mouse from the
/// profile meanwhile, so a press never does two things.
/// </summary>
public sealed class GamepadNavigator(Window window, ShellViewModel shell, HostClient host, SettingsStore settings, Func<ScrollViewer?> pageScroller)
{
    private const double RepeatDelayMs = 400, RepeatMs = 110, ScrollPerFrame = 28;
    private const byte StickLow = 48, StickHigh = 207;
    private const Buttons Directions = Buttons.DpadUp | Buttons.DpadDown | Buttons.DpadLeft | Buttons.DpadRight;

    private Buttons _last, _repeating;
    private long _nextRepeat;

    /// <summary>Called once per rendered frame (at most 60 Hz) with the selected controller.</summary>
    public void OnFrame(IControllerView? session)
    {
        if (session is null || !settings.Current.General.GamepadNavigation || !window.IsActive)
        {
            _last = Buttons.None;
            return;
        }
        var s = session.GetState();
        var held = s.Buttons | StickDirections(s.LeftX, s.LeftY);
        var pressed = held & ~_last;
        _last = held;

        // Held directions repeat after a short pause, like a held arrow key.
        var now = Stopwatch.GetTimestamp();
        if ((pressed & Directions) != 0)
        {
            _repeating = pressed & Directions;
            _nextRepeat = now + Ticks(RepeatDelayMs);
        }
        else if ((held & _repeating) != 0 && now >= _nextRepeat)
        {
            pressed |= held & _repeating;
            _nextRepeat = now + Ticks(RepeatMs);
        }
        else if ((held & Directions) == 0) _repeating = Buttons.None;

        Scroll(s.RightY);
        if (pressed == Buttons.None) return;

        var acted = false;
        if ((pressed & Buttons.DpadUp) != 0) acted |= Vertical(up: true);
        if ((pressed & Buttons.DpadDown) != 0) acted |= Vertical(up: false);
        if ((pressed & Buttons.DpadLeft) != 0) acted |= Key(System.Windows.Input.Key.Left);
        if ((pressed & Buttons.DpadRight) != 0) acted |= Key(System.Windows.Input.Key.Right);
        if ((pressed & Buttons.Cross) != 0) acted |= Press();
        if ((pressed & Buttons.Circle) != 0) acted |= Back();
        if ((pressed & Buttons.L1) != 0) acted |= shell.NavigateBy(-1);
        if ((pressed & Buttons.R1) != 0) acted |= shell.NavigateBy(1);
        if (acted && settings.Current.General.UiHaptics) host.UiClick(session);
    }

    private static Buttons StickDirections(byte x, byte y)
    {
        var b = Buttons.None;
        if (y < StickLow) b |= Buttons.DpadUp;
        else if (y > StickHigh) b |= Buttons.DpadDown;
        if (x < StickLow) b |= Buttons.DpadLeft;
        else if (x > StickHigh) b |= Buttons.DpadRight;
        return b;
    }

    /// <summary>Up and down: inside an open list the highlight moves; elsewhere focus goes to the previous or next control.</summary>
    private bool Vertical(bool up)
    {
        if (OpenCombo() is not null) return Key(up ? System.Windows.Input.Key.Up : System.Windows.Input.Key.Down);
        MarkKeyboard();
        if (Keyboard.FocusedElement is not UIElement focused || ReferenceEquals(focused, window))
            return window.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        var moved = focused.MoveFocus(new TraversalRequest(up ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        (Keyboard.FocusedElement as FrameworkElement)?.BringIntoView();
        return moved;
    }

    /// <summary>✕: a list opens; inside one, the highlighted item is chosen; anything else gets Space, as from a keyboard.</summary>
    private bool Press()
    {
        if (OpenCombo() is not null) return Key(System.Windows.Input.Key.Enter);
        if (Keyboard.FocusedElement is ComboBox combo)
        {
            combo.IsDropDownOpen = true;
            return true;
        }
        if (Keyboard.FocusedElement is null) return Vertical(up: false);
        Key(System.Windows.Input.Key.Space, up: false);
        return Key(System.Windows.Input.Key.Space, up: true);
    }

    /// <summary>○: closes an open list, otherwise goes back to the previous page.</summary>
    private bool Back()
    {
        if (OpenCombo() is { } combo)
        {
            combo.IsDropDownOpen = false;
            combo.Focus();
            return true;
        }
        return shell.GoBack();
    }

    /// <summary>The right stick scrolls the page, faster the further it is pushed.</summary>
    private void Scroll(byte y)
    {
        var v = (y - 128) / 128.0;
        if (Math.Abs(v) < 0.25 || pageScroller() is not { } scroller) return;
        scroller.ScrollToVerticalOffset(scroller.VerticalOffset + v * ScrollPerFrame);
    }

    /// <summary>A key through WPF's own input, so lists, sliders and buttons handle it as from a keyboard.</summary>
    private bool Key(Key key, bool up = false)
    {
        if (PresentationSource.FromVisual(window) is not { } source) return false;
        var target = Keyboard.FocusedElement ?? window;
        if (!up)
        {
            var down = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = target };
            InputManager.Current.ProcessInput(down);
            return true;
        }
        var release = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyUpEvent, Source = target };
        InputManager.Current.ProcessInput(release);
        return true;
    }

    /// <summary>A key event the window ignores, so WPF counts the keyboard as the last input and shows focus outlines.</summary>
    private void MarkKeyboard() => Key(System.Windows.Input.Key.F24, up: true);

    private static ComboBox? OpenCombo()
    {
        if (Keyboard.FocusedElement is not DependencyObject focused) return null;
        if (focused is ComboBox { IsDropDownOpen: true } open) return open;
        var item = focused as ComboBoxItem ?? FindParent<ComboBoxItem>(focused);
        return item is not null && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsDropDownOpen: true } combo ? combo : null;
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var d = child; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T found) return found;
        return null;
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000);
}
