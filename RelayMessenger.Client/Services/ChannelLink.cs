using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Channel invite links. The payload is a Meshtastic <c>ChannelSet</c> (name + key per channel) in base64url, the same
/// encoding as the Meshtastic apps' <c>https://meshtastic.org/e/#...</c> links, so those can be pasted to join too.
/// Our links carry it in the URL fragment (<c>https://host/#channel=...</c>): a fragment never reaches the web server,
/// its logs or a proxy, and the key is in it. <c>?channel=...</c> is accepted as well. Each channel also carries its
/// position precision (<c>module_settings.position_precision</c>, 0 = no position sharing), as the Meshtastic apps do.
/// A single-channel link of ours may also say the sharer has notifications on (<c>&amp;notify=1</c>): it only presets the
/// switch on the invite page and grants nothing (a <c>ChannelSettings</c> has no field for it).
/// </summary>
public static class ChannelLink
{
    /// <summary>The URL parameter (fragment or query) that carries the payload.</summary>
    public const string Param = "channel";

    /// <summary>The second parameter of a single-channel link: <c>notify=1</c>, the sharer has notifications on.</summary>
    public const string NotifyParam = "notify";

    /// <summary>Longer input is refused unread: a real link is well under 200 characters.</summary>
    public const int MaxInputLength = 2048;

    /// <summary>A Meshtastic radio has 8 channel slots; a link with more is not a real one.</summary>
    public const int MaxChannels = 8;

    /// <summary>The share link for <paramref name="channel"/>: <c>{baseUri}#channel={payload}</c>, with <c>&amp;notify=1</c> when its notifications switch is on (never for a channel with no encryption).</summary>
    public static string ShareUrl(string baseUri, ChannelConfig channel)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var root = baseUri.Split('#', 2)[0].Split('?', 2)[0];
        var link = $"{root}#{Param}={Encode(channel)}";
        return channel.Notify && !NotificationText.IsKeyless(channel) ? $"{link}&{NotifyParam}=1" : link;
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
    /// query, and every <c>notify</c> parameter (so a reload does not offer it again). <paramref name="clean"/> is
    /// the same address without them. <paramref name="link"/> is what <see cref="TryParse"/> reads: the bare payload, or
    /// <c>channel=...&amp;notify=1</c> when there was one. A <c>notify</c> without a channel is taken too and does not parse.
    /// </summary>
    public static bool TryTakeFromUri(string uri, out string link, out string clean)
    {
        link = string.Empty;
        clean = uri;
        if (string.IsNullOrEmpty(uri)) return false;

        var hash = uri.IndexOf('#');
        var fragment = hash >= 0 ? uri[(hash + 1)..] : string.Empty;
        var beforeHash = hash >= 0 ? uri[..hash] : uri;
        var mark = beforeHash.IndexOf('?');
        var query = mark >= 0 ? beforeHash[(mark + 1)..] : string.Empty;
        var path = mark >= 0 ? beforeHash[..mark] : beforeHash;

        var inFragment = TakeNotify(fragment, out var keptFragment);
        var inQuery = TakeNotify(query, out var keptQuery);
        var push = inFragment ?? inQuery; // the notify value

        string? payload = null;
        if (TakeParam(keptFragment, out var fromFragment, out var restFragment))
            (payload, keptFragment) = (fromFragment, restFragment);
        else if (TakeParam(keptQuery, out var fromQuery, out var restQuery))
            (payload, keptQuery) = (fromQuery, restQuery);
        if (payload is null && push is null) return false;

        link = push is null ? payload!
            : (payload is null ? string.Empty : $"{Param}={Uri.EscapeDataString(payload)}&") + $"{NotifyParam}={Uri.EscapeDataString(push)}";
        clean = path + (keptQuery.Length > 0 ? "?" + keptQuery : string.Empty) + (keptFragment.Length > 0 ? "#" + keptFragment : string.Empty);
        return true;
    }

    /// <summary>
    /// Reads the channels from an invite: one of our links, a Meshtastic channel link (<c>meshtastic.org/e/#...</c>)
    /// or the bare payload. Unnamed channels get their preset's name, as on a radio ("LongFast"). A link with one channel gives
    /// it <c>Notify</c> on when the link says <c>notify=1</c> (anything else is ignored; so is it on a channel with no
    /// encryption); a link with several ignores it.
    /// </summary>
    public static bool TryParse(string? input, out IReadOnlyList<ChannelConfig> channels, out string? error)
    {
        channels = [];
        error = null;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0) { error = "Paste a channel link."; return false; }
        if (text.Length > MaxInputLength) { error = "That is not a channel link."; return false; }

        var payload = FindPayload(text, out var push);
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
        var primaryPsk = Convert.ToBase64String(set.Settings[0].Psk.ToByteArray());
        var index = 0;
        foreach (var s in set.Settings)
        {
            var name = s.Name.Trim();
            if (name.Length == 0) name = PresetName(set.LoraConfig);
            var psk = Convert.ToBase64String(s.Psk.ToByteArray());
            // A secondary (any entry after the first) with an empty PSK borrows the primary's key (firmware Channels::getKey).
            if (index++ > 0 && s.Psk.IsEmpty) psk = primaryPsk;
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
        if (list.Count == 1 && push == "1" && !NotificationText.IsKeyless(list[0]))
            list[0] = list[0] with { Notify = true };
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

    private static string? FindPayload(string text, out string? push)
    {
        push = null;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!TryTakeFromUri(text, out var ours, out _))
            {
                // Meshtastic: https://meshtastic.org/e/#<payload> (Android adds "?add=true" inside the fragment).
                var hash = text.IndexOf('#');
                if (hash < 0) return null;
                var path = text[..hash].TrimEnd('/');
                if (!path.EndsWith("/e", StringComparison.OrdinalIgnoreCase)) return null;
                return text[(hash + 1)..].Split('?', 2)[0];
            }
            text = ours;
        }
        // A bare payload, or "channel=..." (perhaps with "&notify=1") on its own.
        push = TakeNotify(text.TrimStart('#', '?'), out var rest);
        if (TakeParam(rest, out var p, out _)) return p;
        return push is null ? text.TrimStart('#') : null;
    }

    /// <summary>Takes every <c>notify=value</c> out of the parameters and returns the first value (maybe empty), or null when there is none.</summary>
    private static string? TakeNotify(string parameters, out string rest)
    {
        rest = parameters;
        string? value = null;
        var kept = new List<string>();
        foreach (var part in parameters.Split('&'))
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (!string.Equals(key, NotifyParam, StringComparison.OrdinalIgnoreCase)) kept.Add(part);
            else value ??= Uri.UnescapeDataString(eq >= 0 ? part[(eq + 1)..] : string.Empty);
        }
        if (value is not null) rest = string.Join('&', kept);
        return value;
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
