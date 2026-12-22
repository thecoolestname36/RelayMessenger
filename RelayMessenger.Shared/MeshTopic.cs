namespace RelayMessenger.Shared;

/// <summary>
/// The one parser of the topic a mesh envelope travels on: <c>msh/{region…}/2/e/{channel}/{gateway}</c>. The region may have
/// several levels, and so may a radio's channel name (the web app allows no <c>/</c> in one).
/// </summary>
public static class MeshTopic
{
    public const string Prefix = "msh/";
    private const string Marker = "/2/e/";

    /// <summary>The channel level of a DM sealed for one node (<c>…/2/e/PKI/…</c>).</summary>
    public const string PkiChannel = "PKI";

    /// <summary>
    /// The largest payload on <c>msh/</c>. Firmware builds and takes its MQTT packets in a buffer of 1,024 bytes, topic
    /// included, so this leaves room and still keeps one publish from costing every subscriber megabytes.
    /// </summary>
    public const int MaxPayloadLength = 4_096;

    /// <summary>True for an envelope topic, with its channel level.</summary>
    public static bool TryParse(string? topic, out ReadOnlySpan<char> channel)
    {
        channel = default;
        if (topic is null || !topic.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var marker = topic.IndexOf(Marker, StringComparison.Ordinal);
        if (marker < 0) return false;
        var rest = topic.AsSpan(marker + Marker.Length);
        var gateway = rest.LastIndexOf('/');
        if (gateway <= 0 || gateway == rest.Length - 1) return false;
        channel = rest[..gateway];
        return true;
    }

    /// <summary>True for an envelope topic.</summary>
    public static bool IsEnvelope(string? topic) => TryParse(topic, out _);

    /// <summary>False for a topic nobody may publish to: MQTT forbids wildcards in one, and control characters would forge log lines.</summary>
    public static bool IsPublishable(string topic)
    {
        foreach (var c in topic)
            if (c is '+' or '#' || char.IsControl(c)) return false;
        return true;
    }
}
