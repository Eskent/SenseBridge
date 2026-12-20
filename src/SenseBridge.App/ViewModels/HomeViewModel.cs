using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SenseBridge.App.Localization;
using SenseBridge.Diagnostics;

namespace SenseBridge.App.ViewModels;

/// <summary>A driver line on Home: product name and its state in the current language.</summary>
public sealed class DriverRow(DriverStatus status) : LocalizedObject
{
    public string Product => status.Service switch
    {
        "usbip2_ude" => $"usbip-win2 ({Loc.T("Drivers.VirtualDevice")})",
        "usbip2_filter" => $"usbip-win2 ({Loc.T("Drivers.Filter")})",
        _ => status.Product,
    };
    public bool Installed { get; } = status.Installed;
    public string Status => Installed ? Loc.F("Drivers.Installed", status.Version ?? "") : Loc.T("Drivers.NotInstalled");
}

/// <summary>Home (SPEC §8.5 item 1): the controller card, quick lighting scenes, quick actions and system checks.</summary>
public sealed partial class HomeViewModel(ShellViewModel shell, LightingViewModel lighting) : ObservableObject
{
    public ShellViewModel Shell { get; } = shell;
    public LightingViewModel Lighting { get; } = lighting;
    public IReadOnlyList<DriverRow> Drivers { get; } = [.. DriverCheck.Run().Select(d => new DriverRow(d))];
    public bool DriversMissing => Drivers.Any(d => !d.Installed);

    [RelayCommand]
    private void Go(string key) => Shell.Navigate(key);
}
