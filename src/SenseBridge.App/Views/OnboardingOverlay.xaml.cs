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
            if (!IsVisible)
            {
                // An endless animation keeps WPF ticking at 60 Hz even when nothing shows it.
                WaitingDot.BeginAnimation(OpacityProperty, null);
                return;
            }
            BuildDots();
            NextButton.Focus();
            var pulse = new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
            WaitingDot.BeginAnimation(OpacityProperty, Reduce ? null : pulse);
        };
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
