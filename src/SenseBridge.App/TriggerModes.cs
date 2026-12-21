using SenseBridge.App.Localization;
using SenseBridge.Protocol;
using SenseBridge.Triggers;

namespace SenseBridge.App;

/// <summary>A trigger effect parameter; <see cref="Id"/> is also its text key (Trigger.Param.*).</summary>
public sealed record TriggerParam(string Id, int Min, int Max, int Default)
{
    public string Name => Loc.T($"Trigger.Param.{Id}");
}

/// <summary>A trigger mode as the window shows it: its localized name over the mode Core builds (<see cref="TriggerModes"/>).</summary>
public sealed class TriggerMode(TriggerModeDef def) : LocalizedObject
{
    public TriggerModeDef Def { get; } = def;
    public string Id => Def.Id;
    public string Name => Loc.T($"Trigger.Mode.{Id}");
    public TriggerParam[] Params { get; } = [.. def.Params.Select(p => new TriggerParam(p.Id, p.Min, p.Max, p.Default))];
    public TriggerModeDef.BuildFn Build => Def.Build;

    public override string ToString() => Name;

    public static IReadOnlyList<TriggerMode> All { get; } = [.. TriggerModes.All.Select(m => new TriggerMode(m))];
}
