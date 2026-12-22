using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SenseBridge.App.ViewModels;

/// <summary>
/// A message that stays on screen until it is resolved (SPEC §8.8): what happened, what to do, and up to two answers.
/// The host's ones close when the host says they are resolved; the window's own close when answered.
/// </summary>
public sealed partial class AttentionItem(string code, string title, string text, string? yes, string? no, Action<bool>? answer)
    : ObservableObject
{
    public string Code { get; } = code;
    public string Title { get; } = title;
    public string Text { get; } = text;
    public string? YesText { get; } = yes;
    public string? NoText { get; } = no;

    [RelayCommand]
    private void Yes() => answer?.Invoke(true);

    [RelayCommand]
    private void No() => answer?.Invoke(false);
}
