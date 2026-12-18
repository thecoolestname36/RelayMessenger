namespace RelayMessenger.Shared.Services;

/// <summary>
/// The topic of a Direct message, <c>web/1/{kind}/{to}/{from}</c> (docs/direct-delivery-plan.md, Topics): <c>to</c> and
/// <c>from</c> are whole X25519 public keys as 64 lower-case hex digits, never node numbers (a second key with the same
/// number can be made). The one place that knows this form; the relay, Relay Services and the web app all go through it.
/// </summary>
public sealed record WebTopic
{
    public const string Prefix = "web/";
    public const string Version = "web/1/";

    public const string Text = "text";
    public const string Mode = "mode";
    /// <summary>"These texts of yours are here" (docs/dm-confirmation-plan.md).</summary>
    public const string Ack = "ack";
    /// <summary>An emoji reaction to a message of the conversation, as Meshtastic's (docs/reactions-plan.md). Never alerts.</summary>
    public const string React = "react";

    /// <summary>The filter a history or push service account subscribes to for texts.</summary>
    public const string ServiceTextFilter = Version + Text + "/#";
    /// <summary>The filter a history service account subscribes to for modes.</summary>
    public const string ServiceModeFilter = Version + Mode + "/#";
    /// <summary>The filter a history service account subscribes to for confirmations.</summary>
    public const string ServiceAckFilter = Version + Ack + "/#";
    /// <summary>The filter a history service account subscribes to for reactions.</summary>
    public const string ServiceReactFilter = Version + React + "/#";

    private const int KeyHexLength = 64;

    private WebTopic(string kind, string to, string from) => (Kind, To, From) = (kind, to, from);

    public string Kind { get; }
    /// <summary>The recipient's public key, 64 lower-case hex digits.</summary>
    public string To { get; }
    /// <summary>The sender's public key, 64 lower-case hex digits.</summary>
    public string From { get; }

    public byte[] ToKey => Convert.FromHexString(To);
    public byte[] FromKey => Convert.FromHexString(From);
    public uint ToNode => MeshNodeNumber.FromPublicKey(ToKey);
    public uint FromNode => MeshNodeNumber.FromPublicKey(FromKey);

    /// <summary>The topic string, <c>web/1/{kind}/{to}/{from}</c>.</summary>
    public string Topic => $"{Version}{Kind}/{To}/{From}";

    public static bool IsKnownKind(string? kind) => kind is Text or Mode or Ack or React;

    /// <summary>The filter for what is sent to this key, <c>web/1/+/{key}/+</c>.</summary>
    public static string ToMeFilter(ReadOnlySpan<byte> key) => $"{Version}+/{Hex(key)}/+";

    /// <summary>The filter for what this key sends (its other devices), <c>web/1/+/+/{key}</c>.</summary>
    public static string FromMeFilter(ReadOnlySpan<byte> key) => $"{Version}+/+/{Hex(key)}";

    /// <summary>Throws for an unknown kind, a key that is not 32 bytes, or <c>to</c> = <c>from</c>.</summary>
    public static WebTopic Build(string kind, ReadOnlySpan<byte> to, ReadOnlySpan<byte> from)
    {
        if (!IsKnownKind(kind)) throw new ArgumentException("Unknown kind.", nameof(kind));
        var toHex = Hex(to);
        var fromHex = Hex(from);
        if (toHex == fromHex) throw new ArgumentException("A Direct message is between two keys.", nameof(from));
        return new WebTopic(kind, toHex, fromHex);
    }

    /// <summary>The exact form only; false for anything else, and never throws.</summary>
    public static bool TryParse(string? topic, out WebTopic parsed)
    {
        parsed = null!;
        if (topic is null) return false;
        var parts = topic.Split('/');
        if (parts.Length != 5 || parts[0] != "web" || parts[1] != "1" || !IsKnownKind(parts[2]) ||
            !IsKeyHex(parts[3]) || !IsKeyHex(parts[4]) || parts[3] == parts[4]) return false;
        parsed = new WebTopic(parts[2], parts[3], parts[4]);
        return true;
    }

    private static string Hex(ReadOnlySpan<byte> key)
    {
        if (key.Length != RelayIdentityProof.KeyLength) throw new ArgumentException("A key is 32 bytes.", nameof(key));
        return Convert.ToHexStringLower(key);
    }

    private static bool IsKeyHex(string s)
    {
        if (s.Length != KeyHexLength) return false;
        foreach (var c in s)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }
}
