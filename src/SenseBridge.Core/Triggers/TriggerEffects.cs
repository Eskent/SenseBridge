// Trigger effect byte packing ported from "TriggerEffectGenerator" by John "Nielk1" Klein
// (gist 6d54cc2c00d2201ccb8c2720ad7538db), rewritten for SenseBridge.
//
// MIT License — Copyright (c) 2021-2022 John "Nielk1" Klein
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of
// the Software.
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
// THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.

using SenseBridge.Protocol;

namespace SenseBridge.Triggers;

/// <summary>
/// Factories for the 11-byte DualSense trigger effect block. PROTOCOL.md §5.
/// Each returns false for invalid parameters (and leaves the effect unchanged).
/// Zero strength / amplitude / frequency produce <see cref="Off"/>.
/// </summary>
public static class TriggerEffects
{
    public const byte ModeOff = 0x05;
    public const byte ModeFeedback = 0x21;
    public const byte ModeBow = 0x22;
    public const byte ModeGalloping = 0x23;
    public const byte ModeWeapon = 0x25;
    public const byte ModeVibration = 0x26;
    public const byte ModeMachine = 0x27;
    public const byte ModeSimpleFeedback = 0x01;
    public const byte ModeSimpleWeapon = 0x02;
    public const byte ModeSimpleVibration = 0x06;
    public const byte ModeLimitedFeedback = 0x11;
    public const byte ModeLimitedWeapon = 0x12;

    /// <summary>
    /// Where an effect acts, as fractions of trigger travel, and a short mode name — for drawing the effect zone
    /// over the trigger scale (SPEC §8.7). Positions 0-9 are tenths of travel. False for "off" and unknown modes.
    /// </summary>
    public static bool TryGetZone(in TriggerEffect e, out double from, out double to, out string name)
    {
        from = to = 0;
        name = "";
        int zones = e[1] | (e[2] << 8);
        int first = -1, last = -1;
        for (var i = 0; i < 10; i++)
        {
            if ((zones & (1 << i)) == 0) continue;
            if (first < 0) first = i;
            last = i;
        }
        switch (e[0])
        {
            case ModeFeedback or ModeVibration when first >= 0:
                (from, to, name) = (first / 10.0, (last + 1) / 10.0, e[0] == ModeFeedback ? "Feedback" : "Vibration");
                return true;
            case ModeWeapon or ModeBow or ModeGalloping or ModeMachine when first >= 0 && last > first:
                (from, to) = (first / 10.0, last / 10.0);
                name = e[0] switch { ModeWeapon => "Weapon", ModeBow => "Bow", ModeGalloping => "Galloping", _ => "Machine" };
                return true;
            case ModeSimpleFeedback or ModeLimitedFeedback:
                (from, to, name) = (e[1] / 255.0, 1, "Rigid");
                return true;
            case ModeSimpleWeapon or ModeLimitedWeapon when e[2] > e[1]:
                (from, to, name) = (e[1] / 255.0, e[2] / 255.0, "Section");
                return true;
            case ModeSimpleVibration:
                (from, to, name) = (e[3] / 255.0, 1, "Pulse");
                return true;
            default:
                return false;
        }
    }

    public static void Off(ref TriggerEffect e)
    {
        Clear(ref e);
        e[0] = ModeOff;
    }

    /// <summary>Resistance from <paramref name="position"/> (0-9) to the end, <paramref name="strength"/> 0-8.</summary>
    public static bool Feedback(ref TriggerEffect e, int position, int strength)
    {
        if (position is < 0 or > 9 || strength is < 0 or > 8) return false;
        if (strength == 0)
        {
            Off(ref e);
            return true;
        }

        var force = (uint)((strength - 1) & 0x07);
        uint forceZones = 0;
        ushort activeZones = 0;
        for (var i = position; i < 10; i++)
        {
            forceZones |= force << (3 * i);
            activeZones |= (ushort)(1 << i);
        }
        WriteZones(ref e, ModeFeedback, activeZones, forceZones);
        return true;
    }

    /// <summary>Gun-trigger "click": start 2-7, end start+1..8, strength 0-8.</summary>
    public static bool Weapon(ref TriggerEffect e, int startPosition, int endPosition, int strength)
    {
        if (startPosition is < 2 or > 7 || endPosition < startPosition + 1 || endPosition > 8 ||
            strength is < 0 or > 8) return false;
        if (strength == 0)
        {
            Off(ref e);
            return true;
        }

        var zones = (ushort)((1 << startPosition) | (1 << endPosition));
        Clear(ref e);
        e[0] = ModeWeapon;
        e[1] = (byte)zones;
        e[2] = (byte)(zones >> 8);
        e[3] = (byte)(strength - 1);
        return true;
    }

    /// <summary>Vibration from <paramref name="position"/> (0-9), amplitude 0-8, frequency 0-255 Hz.</summary>
    public static bool Vibration(ref TriggerEffect e, int position, int amplitude, int frequency)
    {
        if (position is < 0 or > 9 || amplitude is < 0 or > 8 || frequency is < 0 or > 255) return false;
        if (amplitude == 0 || frequency == 0)
        {
            Off(ref e);
            return true;
        }

        var strength = (uint)((amplitude - 1) & 0x07);
        uint amplitudeZones = 0;
        ushort activeZones = 0;
        for (var i = position; i < 10; i++)
        {
            amplitudeZones |= strength << (3 * i);
            activeZones |= (ushort)(1 << i);
        }
        WriteZones(ref e, ModeVibration, activeZones, amplitudeZones);
        e[9] = (byte)frequency;
        return true;
    }

    /// <summary>Per-zone resistance, 10 values 0-8.</summary>
    public static bool MultiplePositionFeedback(ref TriggerEffect e, ReadOnlySpan<byte> strength)
    {
        if (strength.Length != 10) return false;
        if (!PackPerZone(strength, out var activeZones, out var forceZones)) return false;
        if (activeZones == 0)
        {
            Off(ref e);
            return true;
        }
        WriteZones(ref e, ModeFeedback, activeZones, forceZones);
        return true;
    }

    /// <summary>Linear resistance ramp: start 0-8, end start+1..9, strengths 1-8.</summary>
    public static bool SlopeFeedback(ref TriggerEffect e, int startPosition, int endPosition, int startStrength, int endStrength)
    {
        if (startPosition is < 0 or > 8 || endPosition < startPosition + 1 || endPosition > 9 ||
            startStrength is < 1 or > 8 || endStrength is < 1 or > 8) return false;

        Span<byte> strength = stackalloc byte[10];
        var slope = (endStrength - startStrength) / (double)(endPosition - startPosition);
        for (var i = startPosition; i < 10; i++)
        {
            strength[i] = i <= endPosition
                ? (byte)Math.Round(startStrength + slope * (i - startPosition))
                : (byte)endStrength;
        }
        return MultiplePositionFeedback(ref e, strength);
    }

    /// <summary>Per-zone vibration amplitude (10 values 0-8) at one frequency.</summary>
    public static bool MultiplePositionVibration(ref TriggerEffect e, int frequency, ReadOnlySpan<byte> amplitude)
    {
        if (amplitude.Length != 10 || frequency is < 0 or > 255) return false;
        if (!PackPerZone(amplitude, out var activeZones, out var amplitudeZones)) return false;
        if (frequency == 0 || activeZones == 0)
        {
            Off(ref e);
            return true;
        }
        WriteZones(ref e, ModeVibration, activeZones, amplitudeZones);
        e[9] = (byte)frequency;
        return true;
    }

    /// <summary>Bow string: start 0-8, end start+1..8, strength 0-8, snap force 0-8.</summary>
    public static bool Bow(ref TriggerEffect e, int startPosition, int endPosition, int strength, int snapForce)
    {
        if (startPosition is < 0 or > 8 || endPosition < startPosition + 1 || endPosition > 8 ||
            strength is < 0 or > 8 || snapForce is < 0 or > 8) return false;
        if (strength == 0 || snapForce == 0)
        {
            Off(ref e);
            return true;
        }

        var zones = (ushort)((1 << startPosition) | (1 << endPosition));
        var forcePair = (ushort)(((strength - 1) & 0x07) | (((snapForce - 1) & 0x07) << 3));
        Clear(ref e);
        e[0] = ModeBow;
        e[1] = (byte)zones;
        e[2] = (byte)(zones >> 8);
        e[3] = (byte)forcePair;
        e[4] = (byte)(forcePair >> 8);
        return true;
    }

    /// <summary>Horse gallop: start 0-8, end start+1..9, first foot 0-6, second foot first+1..7, frequency.</summary>
    public static bool Galloping(ref TriggerEffect e, int startPosition, int endPosition, int firstFoot, int secondFoot, int frequency)
    {
        if (startPosition is < 0 or > 8 || endPosition < startPosition + 1 || endPosition > 9 ||
            firstFoot is < 0 or > 6 || secondFoot < firstFoot + 1 || secondFoot > 7 ||
            frequency is < 0 or > 255) return false;
        if (frequency == 0)
        {
            Off(ref e);
            return true;
        }

        var zones = (ushort)((1 << startPosition) | (1 << endPosition));
        var timeAndRatio = (byte)((secondFoot & 0x07) | ((firstFoot & 0x07) << 3));
        Clear(ref e);
        e[0] = ModeGalloping;
        e[1] = (byte)zones;
        e[2] = (byte)(zones >> 8);
        e[3] = timeAndRatio;
        e[4] = (byte)frequency;
        return true;
    }

    /// <summary>Machine: start 0-8, end start+1..9, amplitudes A/B 0-7, frequency, period.</summary>
    public static bool Machine(ref TriggerEffect e, int startPosition, int endPosition, int amplitudeA, int amplitudeB, int frequency, int period)
    {
        if (startPosition is < 0 or > 8 || endPosition < startPosition + 1 || endPosition > 9 ||
            amplitudeA is < 0 or > 7 || amplitudeB is < 0 or > 7 ||
            frequency is < 0 or > 255 || period is < 0 or > 255) return false;
        if (frequency == 0)
        {
            Off(ref e);
            return true;
        }

        var zones = (ushort)((1 << startPosition) | (1 << endPosition));
        var strengthPair = (byte)((amplitudeA & 0x07) | ((amplitudeB & 0x07) << 3));
        Clear(ref e);
        e[0] = ModeMachine;
        e[1] = (byte)zones;
        e[2] = (byte)(zones >> 8);
        e[3] = strengthPair;
        e[4] = (byte)frequency;
        e[5] = (byte)period;
        return true;
    }

    /// <summary>Legacy "Rigid": raw position and strength bytes.</summary>
    public static void SimpleFeedback(ref TriggerEffect e, byte position, byte strength)
    {
        Clear(ref e);
        e[0] = ModeSimpleFeedback;
        e[1] = position;
        e[2] = strength;
    }

    public static void SimpleWeapon(ref TriggerEffect e, byte startPosition, byte endPosition, byte strength)
    {
        Clear(ref e);
        e[0] = ModeSimpleWeapon;
        e[1] = startPosition;
        e[2] = endPosition;
        e[3] = strength;
    }

    /// <summary>Legacy "Pulse".</summary>
    public static void SimpleVibration(ref TriggerEffect e, byte position, byte amplitude, byte frequency)
    {
        Clear(ref e);
        e[0] = ModeSimpleVibration;
        e[1] = frequency;
        e[2] = amplitude;
        e[3] = position;
    }

    public static bool LimitedFeedback(ref TriggerEffect e, byte position, byte strength)
    {
        if (strength > 10) return false;
        Clear(ref e);
        e[0] = ModeLimitedFeedback;
        e[1] = position;
        e[2] = strength;
        return true;
    }

    public static bool LimitedWeapon(ref TriggerEffect e, byte startPosition, byte endPosition, byte strength)
    {
        if (startPosition < 0x10 || endPosition < startPosition || endPosition > startPosition + 100 || strength > 10)
            return false;
        Clear(ref e);
        e[0] = ModeLimitedWeapon;
        e[1] = startPosition;
        e[2] = endPosition;
        e[3] = strength;
        return true;
    }

    private static bool PackPerZone(ReadOnlySpan<byte> values, out ushort activeZones, out uint zones)
    {
        activeZones = 0;
        zones = 0;
        for (var i = 0; i < 10; i++)
        {
            var v = values[i];
            if (v > 8) return false;
            if (v == 0) continue;
            zones |= (uint)((v - 1) & 0x07) << (3 * i);
            activeZones |= (ushort)(1 << i);
        }
        return true;
    }

    private static void WriteZones(ref TriggerEffect e, byte mode, ushort activeZones, uint zones)
    {
        Clear(ref e);
        e[0] = mode;
        e[1] = (byte)activeZones;
        e[2] = (byte)(activeZones >> 8);
        e[3] = (byte)zones;
        e[4] = (byte)(zones >> 8);
        e[5] = (byte)(zones >> 16);
        e[6] = (byte)(zones >> 24);
    }

    private static void Clear(ref TriggerEffect e) => ((Span<byte>)e).Clear();
}
