using SenseBridge.Protocol;
using SenseBridge.Triggers;

namespace SenseBridge.Tests;

/// <summary>Expected blocks derived by hand from the packing rules in PROTOCOL.md §5.</summary>
public class TriggerEffectsTests
{
    private static byte[] Bytes(in TriggerEffect e) => ((ReadOnlySpan<byte>)e).ToArray();

    [Fact]
    public void Off()
    {
        var e = new TriggerEffect();
        TriggerEffects.Off(ref e);
        Assert.Equal(new byte[] { 0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void FeedbackFromZone5Strength8()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Feedback(ref e, 5, 8));
        // zones 5..9 active → 0x03E0; force 7 in zones 5..9 → bits 15..29 set → 0x3FFF8000
        Assert.Equal(new byte[] { 0x21, 0xE0, 0x03, 0x00, 0x80, 0xFF, 0x3F, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void FeedbackZeroStrengthIsOff()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Feedback(ref e, 3, 0));
        Assert.Equal(0x05, e[0]);
    }

    [Fact]
    public void Weapon()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Weapon(ref e, 2, 6, 8));
        Assert.Equal(new byte[] { 0x25, 0x44, 0x00, 0x07, 0, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Theory]
    [InlineData(1, 6, 8)]  // start too low
    [InlineData(5, 5, 8)]  // end not after start
    [InlineData(2, 9, 8)]  // end too high
    [InlineData(2, 6, 9)]  // strength too high
    public void WeaponRejectsInvalid(int start, int end, int strength)
    {
        var e = TriggerEffect.Off;
        Assert.False(TriggerEffects.Weapon(ref e, start, end, strength));
        Assert.Equal(0x05, e[0]);
    }

    [Fact]
    public void Vibration()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Vibration(ref e, 9, 2, 40));
        // zone 9 only: active 0x0200; amplitude 1 at bits 27..29 → 0x08000000
        Assert.Equal(new byte[] { 0x26, 0x00, 0x02, 0x00, 0x00, 0x00, 0x08, 0, 0, 40, 0 }, Bytes(e));
    }

    [Fact]
    public void SlopeFeedbackIsMonotonic()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.SlopeFeedback(ref e, 0, 9, 1, 8));
        Assert.Equal(0x21, e[0]);
        Assert.Equal(0xFF, e[1]);
        Assert.Equal(0x03, e[2]);
        uint zones = (uint)(e[3] | e[4] << 8 | e[5] << 16 | e[6] << 24);
        var prev = -1;
        for (var i = 0; i < 10; i++)
        {
            var f = (int)((zones >> (3 * i)) & 7);
            Assert.True(f >= prev);
            prev = f;
        }
        Assert.Equal(0, (int)(zones & 7));
        Assert.Equal(7, (int)((zones >> 27) & 7));
    }

    [Fact]
    public void Bow()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Bow(ref e, 1, 4, 8, 8));
        // zones (1<<1)|(1<<4) = 0x12; forcePair 7 | 7<<3 = 0x3F
        Assert.Equal(new byte[] { 0x22, 0x12, 0x00, 0x3F, 0x00, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void Galloping()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Galloping(ref e, 0, 9, 2, 5, 30));
        // zones 0x0201; timeAndRatio 5 | 2<<3 = 0x15
        Assert.Equal(new byte[] { 0x23, 0x01, 0x02, 0x15, 30, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void Machine()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Machine(ref e, 1, 9, 3, 7, 5, 10));
        // zones 0x0202; strengthPair 3 | 7<<3 = 0x3B
        Assert.Equal(new byte[] { 0x27, 0x02, 0x02, 0x3B, 5, 10, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void LegacySimpleVibrationOrder()
    {
        var e = new TriggerEffect();
        TriggerEffects.SimpleVibration(ref e, position: 1, amplitude: 2, frequency: 3);
        Assert.Equal(new byte[] { 0x06, 3, 2, 1, 0, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void MultiplePositionFeedbackSkipsZeroZones()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.MultiplePositionFeedback(ref e, [0, 8, 0, 0, 0, 0, 0, 0, 0, 1]));
        // active zones 1 and 9 → 0x0202; zone1 force 7 → 0x38, zone9 force 0
        Assert.Equal(new byte[] { 0x21, 0x02, 0x02, 0x38, 0, 0, 0, 0, 0, 0, 0 }, Bytes(e));
    }

    [Fact]
    public void ZonesForTheTriggerScale()
    {
        var e = new TriggerEffect();
        Assert.True(TriggerEffects.Weapon(ref e, 2, 6, 8));
        Assert.True(TriggerEffects.TryGetZone(e, out var from, out var to, out var name));
        Assert.Equal((0.2, 0.6, "Weapon"), (from, to, name));

        Assert.True(TriggerEffects.Feedback(ref e, 3, 5));
        Assert.True(TriggerEffects.TryGetZone(e, out from, out to, out name));
        Assert.Equal((0.3, 1.0, "Feedback"), (from, to, name));

        Assert.False(TriggerEffects.TryGetZone(TriggerEffect.Off, out _, out _, out _));
    }

    [Fact]
    public void ProfilesBuildTheirEffectsByModeAndValues()
    {
        var byName = new TriggerEffect();
        Assert.True(TriggerModes.TryBuild("weapon", [3, 6, 6], ref byName));
        var direct = new TriggerEffect();
        TriggerEffects.Weapon(ref direct, 3, 6, 6);
        Assert.Equal(Bytes(direct), Bytes(byName));

        // Missing values take the mode's defaults; unknown modes and values out of range build nothing.
        var defaults = new TriggerEffect();
        Assert.True(TriggerModes.TryBuild("feedback", [], ref defaults));
        Assert.False(TriggerModes.TryBuild("laser", [1], ref defaults));
        Assert.False(TriggerModes.TryBuild("feedback", [12, 3], ref defaults));
    }

    [Fact]
    public void ZonesShowWhereAnEffectActs()
    {
        var weapon = TriggerModes.Find("weapon")!.Zones([3, 6, 8]);
        Assert.Equal(10, weapon.Length);
        Assert.Equal(0, weapon[2].Force);
        Assert.All(weapon[3..7], z => Assert.Equal((1.0, false), (z.Force, z.Vibrates)));
        Assert.Equal(0, weapon[7].Force);

        var engine = TriggerModes.Find("vibration")!.Zones([4, 4, 40]);
        Assert.Equal((0.5, true), (engine[9].Force, engine[9].Vibrates));
        Assert.Equal(0, engine[3].Force);

        var brake = TriggerModes.Find("slope")!.Zones([0, 9, 1, 8]);
        Assert.True(brake[0].Force < brake[5].Force && brake[5].Force < brake[9].Force);
        Assert.Equal(1.0, brake[9].Force);
    }

    [Fact]
    public void EveryModesDefaultsBuild()
    {
        foreach (var mode in TriggerModes.All)
        {
            var e = new TriggerEffect();
            Assert.True(mode.Build(ref e, mode.Defaults), mode.Id);
            Assert.Equal(10, mode.Zones(mode.Defaults).Length);
        }
    }
}
