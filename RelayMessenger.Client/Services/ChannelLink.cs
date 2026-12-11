using Google.Protobuf;
using Meshtastic.Protobufs;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Channel invite links. The payload is a Meshtastic <c>ChannelSet</c> (name + key per channel) in base64url, the same
/// encoding as the Meshtastic apps' <c>https://meshtastic.org/e/#...</c> links, so those can be pasted to join too.
/// Our links carry it in the URL fragment (<c>https://host/#channel=...</c>): a fragment never reaches the web server,
/// its logs or a proxy, and the key is in it. <c>?channel=...</c> is accepted as well. Each channel also carries its
/// position precision (<c>module_settings.position_precision</c>, 0 = no position sharing), as the Meshtastic apps do.
/// </summary>
public static class ChannelLink
{
    /// <summary>The URL parameter (fragment or query) that carries the payload.</summary>
    public const string Param = "channel";

    /// <summary>Longer input is refused unread: a real link is well under 200 characters.</summary>
    public const int MaxInputLength = 2048;

    /// <summary>A Meshtastic radio has 8 channel slots; a link with more is not a real one.</summary>
    public const int MaxChannels = 8;

    /// <summary>The share link for <paramref name="channel"/>: <c>{baseUri}#channel={payload}</c>.</summary>
    public static string ShareUrl(string baseUri, ChannelConfig channel)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var root = baseUri.Split('#', 2)[0].Split('?', 2)[0];
        return $"{root}#{Param}={Encode(channel)}";
    }

    /// <summary>The base64url <c>ChannelSet</c> holding just <paramref name="channel"/>.</summary>
    public static string Encode(ChannelConfig channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!ChannelService.TryValidate(channel, out var error)) throw new ArgumentException(error, nameof(channel));
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings
        {
            Name = channel.Name.Trim(),
            Psk = ByteString.CopyFrom(Convert.FromBase64String(channel.Psk?.Trim() ?? string.Empty)),
            // Always set, with an explicit 0 when sharing is off: older firmware and apps may read a missing value as precise.
            ModuleSettings = new ModuleSettings { PositionPrecision = (uint)PositionPrecision.WireBits(channel) },
        });
        return Convert.ToBase64String(set.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Takes an invite out of the address the app was opened with: the <c>channel</c> parameter in the fragment or the
    /// query. <paramref name="clean"/> is the same address without it, for the address bar.
    /// </summary>
    public static bool TryTakeFromUri(string uri, out string payload, out string clean)
    {
        payload = string.Empty;
        clean = uri;
        if (string.IsNullOrEmpty(uri)) return false;

        var hash = uri.IndexOf('#');
        var fragment = hash >= 0 ? uri[(hash + 1)..] : string.Empty;
        var beforeHash = hash >= 0 ? uri[..hash] : uri;
        var mark = beforeHash.IndexOf('?');
        var query = mark >= 0 ? beforeHash[(mark + 1)..] : string.Empty;
        var path = mark >= 0 ? beforeHash[..mark] : beforeHash;

        if (TakeParam(fragment, out var fromFragment, out var restFragment))
        {
            payload = fromFragment;
            clean = path + (query.Length > 0 ? "?" + query : string.Empty) + (restFragment.Length > 0 ? "#" + restFragment : string.Empty);
            return true;
        }
        if (TakeParam(query, out var fromQuery, out var restQuery))
        {
            payload = fromQuery;
            clean = path + (restQuery.Length > 0 ? "?" + restQuery : string.Empty) + (hash >= 0 ? "#" + fragment : string.Empty);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Reads the channels from an invite: one of our links, a Meshtastic channel link (<c>meshtastic.org/e/#...</c>)
    /// or the bare payload. Unnamed channels get their preset's name, as on a radio ("LongFast").
    /// </summary>
    public static bool TryParse(string? input, out IReadOnlyList<ChannelConfig> channels, out string? error)
    {
        channels = [];
        error = null;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0) { error = "Paste a channel link."; return false; }
        if (text.Length > MaxInputLength) { error = "That is not a channel link."; return false; }

        var payload = FindPayload(text);
        if (string.IsNullOrEmpty(payload)) { error = "That is not a channel link."; return false; }

        ChannelSet set;
        try
        {
            set = ChannelSet.Parser.ParseFrom(FromBase64Url(payload));
        }
        catch (Exception ex) when (ex is FormatException or InvalidProtocolBufferException)
        {
            error = "The link is damaged or incomplete.";
            return false;
        }
        if (set.Settings.Count == 0) { error = "The link has no channel in it."; return false; }
        if (set.Settings.Count > MaxChannels) { error = "That is not a channel link."; return false; }

        var list = new List<ChannelConfig>();
        foreach (var s in set.Settings)
        {
            var name = s.Name.Trim();
            if (name.Length == 0) name = PresetName(set.LoraConfig);
            var psk = Convert.ToBase64String(s.Psk.ToByteArray());
            // Missing module settings or 0 = off. A set precision turns on position requests (never broadcasting, which the
            // user chooses) and is capped for the key; off keeps the default precision remembered.
            var wire = (int)Math.Min(s.ModuleSettings?.PositionPrecision ?? 0u, (uint)PositionPrecision.Precise);
            var config = wire > PositionPrecision.Off
                ? new ChannelConfig(name, psk, PositionPrecision.Normalize(wire, psk), BroadcastPosition: false, PositionRequests: true)
                : new ChannelConfig(name, psk);
            if (!ChannelService.TryValidate(config, out var problem))
            {
                error = $"Channel \"{name}\" in the link is not usable: {problem}";
                return false;
            }
            if (list.All(c => c.Name != name)) list.Add(config);
        }
        channels = list;
        return true;
    }

    /// <summary>The name an unnamed channel goes by on a radio: its modem preset's display name (firmware's).</summary>
    public static string PresetName(Config.Types.LoRaConfig? lora)
    {
        if (lora is null) return "LongFast";
        if (!lora.UsePreset && lora.Bandwidth != 0) return "Custom";
        return lora.ModemPreset switch
        {
            Config.Types.LoRaConfig.Types.ModemPreset.LongModerate => "LongMod",
#pragma warning disable CS0612 // deprecated in firmware, but old links still name it
            Config.Types.LoRaConfig.Types.ModemPreset.VeryLongSlow => "VLongSlow",
#pragma warning restore CS0612
            var p when Enum.IsDefined(p) => p.ToString(),
            _ => "LongFast",
        };
    }

    private static string? FindPayload(string text)
    {
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            // A bare payload, or "channel=..." on its own.
            if (TakeParam(text.TrimStart('#', '?'), out var p, out _)) return p;
            return text.TrimStart('#');
        }
        if (TryTakeFromUri(text, out var ours, out _)) return ours;

        // Meshtastic: https://meshtastic.org/e/#<payload> (Android adds "?add=true" inside the fragment).
        var hash = text.IndexOf('#');
        if (hash < 0) return null;
        var path = text[..hash].TrimEnd('/');
        if (!path.EndsWith("/e", StringComparison.OrdinalIgnoreCase)) return null;
        return text[(hash + 1)..].Split('?', 2)[0];
    }

    /// <summary>Finds <c>channel=value</c> among <c>&amp;</c>-separated parameters; <paramref name="rest"/> is the others.</summary>
    private static bool TakeParam(string parameters, out string value, out string rest)
    {
        value = string.Empty;
        rest = parameters;
        if (parameters.Length == 0) return false;
        var parts = parameters.Split('&');
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            var key = eq >= 0 ? parts[i][..eq] : parts[i];
            if (!string.Equals(key, Param, StringComparison.OrdinalIgnoreCase)) continue;
            value = Uri.UnescapeDataString(eq >= 0 ? parts[i][(eq + 1)..] : string.Empty);
            rest = string.Join('&', parts.Where((_, j) => j != i));
            return value.Length > 0;
        }
        return false;
    }

    private static byte[] FromBase64Url(string s)
    {
        var b = s.Trim().Replace('-', '+').Replace('_', '/');
        // A space is a '+' that a form or chat app decoded.
        b = b.Replace(' ', '+').TrimEnd('=');
        b += (b.Length % 4) switch { 2 => "==", 3 => "=", 1 => throw new FormatException("Bad base64 length."), _ => "" };
        return Convert.FromBase64String(b);
    }
}
