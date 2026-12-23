using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using SenseBridge.App.ViewModels;

namespace SenseBridge.App.Views;

/// <summary>Onboarding overlay. Steps cross-fade in 400 ms ("slow", SPEC §8.6); the waiting dot pulses.</summary>
public partial class OnboardingOverlay : UserControl
{
    public OnboardingOverlay()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is INotifyPropertyChanged old) old.PropertyChanged -= OnChanged;
            if (e.NewValue is INotifyPropertyChanged now) now.PropertyChanged += OnChanged;
            BuildDots();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            BuildDots();
            NextButton.Focus();
        };
        // Only the step that waits for a controller shows the dot.
        WaitingDot.IsVisibleChanged += (_, _) => Pulse();
        Loaded += (_, _) =>
        {
            if (_window is not null) return;
            _window = Window.GetWindow(this);
            if (_window is not null) _window.StateChanged += (_, _) => Pulse();
            Pulse();
        };
    }

    private Window? _window;
    private bool _pulsing;

    /// <summary>
    /// The waiting dot pulses only while someone can see it. An endless animation keeps WPF ticking at 60 Hz, and to WPF
    /// everything in a minimised window is still visible.
    /// </summary>
    private void Pulse()
    {
        var on = WaitingDot.IsVisible && !Reduce && _window is { WindowState: not WindowState.Minimized };
        if (on == _pulsing) return;
        _pulsing = on;
        WaitingDot.BeginAnimation(OpacityProperty, on
            ? new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
    }

    private static bool Reduce => !SystemParameters.ClientAreaAnimation;

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(OnboardingViewModel.Step)) return;
        BuildDots();
        if (Reduce) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Steps.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(400)) { EasingFunction = ease });
        var move = new TranslateTransform();
        Steps.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(16, 0, TimeSpan.FromMilliseconds(400)) { EasingFunction = ease });
    }

    private void BuildDots()
    {
        if (DataContext is not OnboardingViewModel vm) return;
        Dots.Items.Clear();
        for (var i = 0; i < OnboardingViewModel.StepCount; i++)
        {
            Dots.Items.Add(new Rectangle
            {
                Width = i == vm.Step ? 20 : 6,
                Height = 6,
                RadiusX = 3,
                RadiusY = 3,
                Margin = new Thickness(0, 0, 6, 0),
                Fill = i == vm.Step ? (Brush)FindResource("Brush.Accent") : (Brush)FindResource("Brush.Surface.3"),
            });
        }
    }
}
