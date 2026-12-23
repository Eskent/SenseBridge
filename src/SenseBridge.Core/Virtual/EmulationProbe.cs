using System.Globalization;
using System.Text.Json;
using SenseBridge.Hid;
using SenseBridge.Protocol;

namespace SenseBridge.Virtual;

/// <summary>What a program other than SenseBridge.Host sees: XInput slots in use and Sony controllers, ours or real.</summary>
public sealed record EmulationProbeResult(IReadOnlyList<int> XInputSlots, int VirtualControllers, int RealControllers)
{
    public string ToJson() => string.Create(CultureInfo.InvariantCulture,
        $$"""{"xinput":[{{string.Join(",", XInputSlots)}}],"virtual":{{VirtualControllers}},"real":{{RealControllers}}}""");

    /// <summary>Reads <see cref="ToJson"/>; null for anything else.</summary>
    public static EmulationProbeResult? FromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new EmulationProbeResult([.. root.GetProperty("xinput").EnumerateArray().Select(e => e.GetInt32())],
                root.GetProperty("virtual").GetInt32(), root.GetProperty("real").GetInt32());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>The answer to "do games see the emulation the way they should?".</summary>
public enum EmulationVerdict
{
    /// <summary>The virtual controller is there and the real one is hidden.</summary>
    Ok,

    /// <summary>No emulation: games see the real controller, as they should.</summary>
    AsItIs,

    /// <summary>The virtual controller is there, but so is the real one: games may see two.</summary>
    BothVisible,

    /// <summary>The virtual controller is not there.</summary>
    VirtualMissing,
}

/// <summary>
/// The emulation check (SPEC stage 2): run in a separate process (<c>sensebridge emulation-check</c>), which is not on
/// HidHide's allow list, so it sees what a game sees. Enumerates only; opens nothing.
/// </summary>
public static class EmulationProbe
{
    /// <summary>
    /// Looks now: XInput slots 1–4 and the Sony controllers this process can see. Asks hidapi itself, because
    /// SenseBridge's own list of controllers leaves the virtual ones out.
    /// </summary>
    public static EmulationProbeResult Run() => Run(XInput.ConnectedSlots(), HidApi.Enumerate);

    internal static EmulationProbeResult Run(IEnumerable<int> xinputSlots, Func<ushort, ushort, IReadOnlyList<HidDeviceInfo>> enumerate) =>
        From(xinputSlots, enumerate(SonyIds.Vendor, 0).Where(d => SonyIds.KindOf(d.ProductId) is not null));

    public static EmulationProbeResult From(IEnumerable<int> xinputSlots, IEnumerable<HidDeviceInfo> sony)
    {
        var devices = sony.ToList();
        return new EmulationProbeResult([.. xinputSlots], devices.Count(d => VirtualIds.IsOurs(d.SerialNumber)),
            devices.Count(d => !VirtualIds.IsOurs(d.SerialNumber)));
    }

    public static EmulationVerdict Judge(EmulationMode mode, EmulationProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (mode == EmulationMode.Off) return EmulationVerdict.AsItIs;
        var virtualSeen = mode == EmulationMode.Xbox360 ? result.XInputSlots.Count > 0 : result.VirtualControllers > 0;
        if (!virtualSeen) return EmulationVerdict.VirtualMissing;
        return result.RealControllers > 0 ? EmulationVerdict.BothVisible : EmulationVerdict.Ok;
    }
}
