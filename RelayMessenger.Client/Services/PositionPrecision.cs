namespace RelayMessenger.Client.Services;

/// <summary>
/// Meshtastic's per-channel position precision (<c>ModuleSettings.position_precision</c> / <c>Position.precision_bits</c>):
/// 0 = the channel does not carry our position, 32 = full precision, 10..19 = the position is rounded to a grid of that
/// many bits per axis. Rules and wording follow the Meshtastic Android app (<c>PositionPrecisionPreference</c>).
/// </summary>
public static class PositionPrecision
{
    public const int Off = 0;
    public const int Precise = 32;
    public const int MinBits = 10;
    public const int MaxBits = 19;
    /// <summary>Meshtastic's default for a channel that shares an approximate position.</summary>
    public const int DefaultBits = 13;
    /// <summary>The finest precision firmware sends on a channel anyone can read (<c>MAX_POSITION_PRECISION_PUBLIC_KEY</c>).</summary>
    public const int MaxPublicKeyBits = 15;

    /// <summary>A channel is "public" when its key is none or the one-byte default (anyone can decrypt it).</summary>
    public static bool UsesPublicKey(string? psk)
    {
        var p = psk?.Trim() ?? string.Empty;
        if (p.Length == 0) return true;
        try { return Convert.FromBase64String(p).Length <= 1; }
        catch (FormatException) { return true; }
    }

    /// <summary>What goes on the wire for a channel: its preference (capped for the key) when it carries our position, else 0.</summary>
    public static int WireBits(ChannelConfig c) => c.SharesPosition ? OnWireBits(c.PositionPrecision, c.Psk) : Off;

    /// <summary>The finest slider value for a channel.</summary>
    public static int FinestBits(string? psk) => UsesPublicKey(psk) ? MaxPublicKeyBits : MaxBits;

    /// <summary>What goes on the wire for a stored value: the public-key ceiling applied (32 on a public key becomes 15).</summary>
    public static int OnWireBits(int bits, string? psk)
    {
        if (bits <= Off) return Off;
        return UsesPublicKey(psk) ? Math.Min(bits, MaxPublicKeyBits) : Math.Min(bits, Precise);
    }

    /// <summary>The value to store: <paramref name="bits"/> clamped to the valid range and capped for the key.</summary>
    public static int Normalize(int bits, string? psk)
    {
        if (bits <= Off) bits = DefaultBits;
        if (bits >= Precise) return OnWireBits(Precise, psk);
        return OnWireBits(Math.Clamp(bits, MinBits, MaxBits), psk);
    }

    /// <summary>
    /// Rounds a coordinate (degrees * 1e7) as Meshtastic firmware does: keep the top <paramref name="bits"/> bits, then add
    /// half a step so the result is the centre of its grid cell. 0 or 32+ bits leave it unchanged.
    /// </summary>
    public static int Truncate(int valueI, int bits)
    {
        if (bits is <= 0 or >= Precise) return valueI;
        var mask = unchecked((int)(uint.MaxValue << (Precise - bits)));
        return unchecked((valueI & mask) + (1 << (Precise - 1 - bits)));
    }

    /// <summary>Radius of the area a position of <paramref name="bits"/> could be in, in metres (Android's table / the web client's formula), or null when precise or off.</summary>
    public static double? RadiusMeters(int bits) => MapOverlayBuilder.PrecisionRadiusMeters(bits);

    /// <summary>"729 m" / "2.9 km".</summary>
    public static string FormatDistance(double meters)
        => meters < 1000 ? $"{Math.Round(meters):0} m" : $"{meters / 1000:0.0} km";

    /// <summary>"±2.9 km" for an approximate precision, "" otherwise.</summary>
    public static string RadiusLabel(int bits)
        => RadiusMeters(bits) is { } r ? $"±{FormatDistance(r)}" : "";

    /// <summary>"precise" or "approximate (±2.9 km)": how a position goes out ("It goes out approximate (±2.9 km)").</summary>
    public static string Mode(int bits, string? psk)
    {
        var wire = OnWireBits(bits, psk);
        return wire >= Precise || wire <= Off ? "precise" : $"approximate ({RadiusLabel(wire)})";
    }

    /// <summary>"precise" or "approximate ±2.9 km" for a stored value on a channel with this key; "off" when it is 0.</summary>
    public static string Summary(int bits, string? psk)
    {
        var wire = OnWireBits(bits, psk);
        if (wire <= Off) return "off";
        return wire >= Precise ? "precise" : $"approximate {RadiusLabel(wire)}";
    }
}
