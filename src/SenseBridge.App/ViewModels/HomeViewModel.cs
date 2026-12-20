using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.Diagnostics;

namespace SenseBridge.App.ViewModels;

/// <summary>Home (SPEC §8.5 item 1): the controller card, quick lighting scenes, quick actions and system checks.</summary>
public sealed partial class HomeViewModel(ShellViewModel shell, LightingViewModel lighting) : ObservableObject
{
    public ShellViewModel Shell { get; } = shell;
    public LightingViewModel Lighting { get; } = lighting;
    public IReadOnlyList<DriverStatus> Drivers { get; } = DriverCheck.Run();
    public bool DriversMissing => Drivers.Any(d => !d.Installed);

    [RelayCommand]
    private void Go(string key) => Shell.Navigate(key);
}
