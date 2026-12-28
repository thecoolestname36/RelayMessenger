using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Channel invite links. The payload is a Meshtastic <c>ChannelSet</c> (name + key per channel) in base64url, the same
/// encoding as the Meshtastic apps' <c>https://meshtastic.org/e/#...</c> links, so those can be pasted to join too.
/// Our links carry it in the URL fragment (<c>https://host/#channel=...</c>): a fragment never reaches the web server,
/// its logs or a proxy, and the key is in it. <c>?channel=...</c> is accepted as well. Each channel also carries its
/// position precision (<c>module_settings.position_precision</c>, 0 = no position sharing), as the Meshtastic apps do.
/// A <c>ChannelSettings</c> has no field for what a single-channel link of ours says beside it: the channel's number
/// (<c>&amp;number=1</c>, 0 to 7, left out when it has none), and that the sharer has notifications on (<c>&amp;notify=1</c>), which
/// only has the app ask after joining, and grants nothing. A link that gives history from when it was made on also has the server's stamp for it
/// (<c>&amp;history=</c>, <see cref="HistoryStamp"/>). How the sharer sends is not in it: everyone starts on Direct.
/// A radio gets a link of its own (<see cref="RadioUrl"/>): Meshtastic's apps do not open ours.
/// </summary>
public static class ChannelLink
{
    /// <summary>The URL parameter (fragment or query) that carries the payload.</summary>
    public const string Param = "channel";

    /// <summary>The second parameter of a single-channel link: <c>notify=1</c>, the sharer has notifications on.</summary>
    public const string NotifyParam = "notify";

    /// <summary>A parameter of a single-channel link: <c>number=1</c>, the channel's number (docs/conversation-modes-plan.md §4.2).</summary>
    public const string NumberParam = "number";

    /// <summary>A parameter of a single-channel link: the server's stamp, for a link that gives history (<see cref="HistoryStamp"/>).</summary>
    public const string HistoryParam = "history";

    /// <summary>What a link says beside its channels: the first value of each parameter, maybe empty; null when it is not there.</summary>
    private readonly record struct Extras(string? Notify, string? Number, string? History)
    {
        public bool Any => Notify is not null || Number is not null || History is not null;
    }

    /// <summary>Longer input is refused unread: a real link is well under 200 characters.</summary>
    public const int MaxInputLength = 2048;

    /// <summary>A Meshtastic radio has 8 channel slots; a link with more is not a real one.</summary>
    public const int MaxChannels = 8;

    /// <summary>
    /// The share link for <paramref name="channel"/>: <c>{baseUri}#channel={payload}</c>, with <c>&amp;number=</c> when it has one,
    /// <c>&amp;notify=1</c> when its notifications switch is on and <c>&amp;history=</c> with <paramref name="history"/>, the stamp the server gave for
    /// this link. Those we joined with ourselves (<see cref="ChannelConfig.LinkStamps"/>) are never handed on.
    /// </summary>
    public static string ShareUrl(string baseUri, ChannelConfig channel, HistoryStamp? history = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        var root = baseUri.Split('#', 2)[0].Split('?', 2)[0];
        var link = $"{root}#{Param}={Encode(channel)}";
        if (channel.Number is { } number) link += $"&{NumberParam}={number}";
        if (channel.Notify) link += $"&{NotifyParam}=1";
        return history is null ? link : $"{link}&{HistoryParam}={history.Text}";
    }

    /// <summary>The base64url <c>ChannelSet</c> holding just <paramref name="channel"/>.</summary>
    public static string Encode(ChannelConfig channel) => LinkPayload.Encode(SetOf(channel));

    /// <summary>
    /// The link for a radio, <c>https://meshtastic.org/e/?add=true#{payload}</c>: the Meshtastic app adds the channel to the ones the
    /// radio has, in its next free place. A channel without a key says so with Meshtastic's key number 0: an added channel with an
    /// empty key would take the primary channel's (firmware <c>Channels::getKey</c>).
    /// </summary>
    public static string RadioUrl(ChannelConfig channel)
        => $"https://meshtastic.org/e/?{AddParam}=true#{LinkPayload.Encode(SetOf(channel, ChannelKey.KindOf(channel.Psk) == ChannelKeyKind.None ? [0] : null))}";

    /// <summary>The parameter of a Meshtastic link whose channels are added to those a radio has, in place of a whole set.</summary>
    private const string AddParam = "add";

    /// <summary>The <c>ChannelSet</c> holding just <paramref name="channel"/>, under its own key or <paramref name="psk"/>.</summary>
    private static byte[] SetOf(ChannelConfig channel, byte[]? psk = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!ChannelService.TryValidate(channel, out var error)) throw new ArgumentException(error, nameof(channel));
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings
        {
            Name = channel.Name.Trim(),
            Psk = ByteString.CopyFrom(psk ?? Convert.FromBase64String(channel.Psk?.Trim() ?? string.Empty)),
            // Always set, with an explicit 0 when sharing is off: older firmware and apps may read a missing value as precise.
            ModuleSettings = new ModuleSettings { PositionPrecision = (uint)PositionPrecision.WireBits(channel) },
        });
        return set.ToByteArray();
    }

    /// <summary>
    /// Takes an invite out of the address the app was opened with: the <c>channel</c> parameter in the fragment or the
    /// query, and every <c>notify</c>, <c>number</c> and <c>history</c> parameter (so a reload does not offer it again). <paramref name="clean"/> is
    /// the same address without them. <paramref name="link"/> is what <see cref="TryParse"/> reads: the bare payload, or
    /// <c>channel=...&amp;number=1&amp;notify=1</c> with those there were. One of them without a channel is taken too and does not parse.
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

        var inFragment = TakeExtras(fragment, out var keptFragment);
        var inQuery = TakeExtras(query, out var keptQuery);
        var extras = new Extras(inFragment.Notify ?? inQuery.Notify, inFragment.Number ?? inQuery.Number, inFragment.History ?? inQuery.History);

        string? payload = null;
        if (TakeParam(keptFragment, out var fromFragment, out var restFragment))
            (payload, keptFragment) = (fromFragment, restFragment);
        else if (TakeParam(keptQuery, out var fromQuery, out var restQuery))
            (payload, keptQuery) = (fromQuery, restQuery);
        if (payload is null && !extras.Any) return false;

        link = !extras.Any ? payload! : string.Join('&', new[] { (Param, payload), (NumberParam, extras.Number), (NotifyParam, extras.Notify), (HistoryParam, extras.History) }
            .Where(p => p.Item2 is not null).Select(p => $"{p.Item1}={Uri.EscapeDataString(p.Item2!)}"));
        clean = path + (keptQuery.Length > 0 ? "?" + keptQuery : string.Empty) + (keptFragment.Length > 0 ? "#" + keptFragment : string.Empty);
        return true;
    }

    /// <summary>
    /// Reads the channels from an invite: one of our links, a Meshtastic channel link (<c>meshtastic.org/e/#...</c>)
    /// or the bare payload. Unnamed channels get their preset's name, as on a radio ("LongFast"). A link of ours with one channel gives
    /// it the link's <c>number</c>, <c>Notify</c> on when it says <c>notify=1</c> and its <c>history</c> stamp (anything else is ignored); with
    /// several it ignores them all. A Meshtastic link is a radio's whole set of channels, which
    /// have the numbers of its order, from 0; one that says <c>add=true</c> gives none.
    /// </summary>
    public static bool TryParse(string? input, out IReadOnlyList<ChannelConfig> channels, out string? error)
    {
        channels = [];
        error = null;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0) { error = "Paste a channel link."; return false; }
        if (text.Length > MaxInputLength) { error = "That is not a channel link."; return false; }

        var payload = FindPayload(text, out var extras, out var wholeSet);
        if (string.IsNullOrEmpty(payload)) { error = "That is not a channel link."; return false; }

        ChannelSet set;
        try
        {
            set = ChannelSet.Parser.ParseFrom(LinkPayload.Decode(payload));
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
        var place = -1;
        foreach (var s in set.Settings)
        {
            var name = s.Name.Trim();
            if (name.Length == 0) name = PresetName(set.LoraConfig);
            var psk = Convert.ToBase64String(s.Psk.ToByteArray());
            // A secondary (any entry after the first) with an empty PSK borrows the primary's key (firmware Channels::getKey).
            if (++place > 0 && s.Psk.IsEmpty) psk = primaryPsk;
            // Missing module settings or 0 = off. A set precision turns on position requests (never broadcasting, which the
            // user chooses) and is capped for the key; off keeps the default precision remembered.
            var wire = (int)Math.Min(s.ModuleSettings?.PositionPrecision ?? 0u, (uint)PositionPrecision.Precise);
            var config = wire > PositionPrecision.Off
                ? new ChannelConfig(name, psk, PositionPrecision.Normalize(wire, psk), BroadcastPosition: false, PositionRequests: true)
                : new ChannelConfig(name, psk);
            if (wholeSet) config = config with { Number = place };
            if (!ChannelService.TryValidate(config, out var problem))
            {
                error = $"Channel \"{name}\" in the link is not usable: {problem}";
                return false;
            }
            if (list.All(c => c.Name != name)) list.Add(config);
        }
        if (list is [var one])
        {
            if (extras.Number is [>= '0' and <= '9' and var digit] && digit - '0' <= ChannelService.MaxNumber) one = one with { Number = digit - '0' };
            if (extras.Notify == "1") one = one with { Notify = true };
            if (HistoryStamp.TryParse(extras.History, out var stamp) && stamp.ForAnyone) one = one with { LinkStamps = stamp.Text };
            list[0] = one;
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

    /// <param name="wholeSet">It is a Meshtastic link that stands for all channels of a radio, not for some to add.</param>
    private static string? FindPayload(string text, out Extras extras, out bool wholeSet)
    {
        extras = default;
        wholeSet = false;
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!TryTakeFromUri(text, out var ours, out _))
            {
                // Meshtastic: https://meshtastic.org/e/#<payload>, with "?add=true" before the fragment or at its end.
                var hash = text.IndexOf('#');
                if (hash < 0) return null;
                var before = text[..hash].Split('?', 2);
                if (!before[0].TrimEnd('/').EndsWith("/e", StringComparison.OrdinalIgnoreCase)) return null;
                var fragment = text[(hash + 1)..].Split('?', 2);
                wholeSet = !SaysAdd(before) && !SaysAdd(fragment);
                return fragment[0];
            }
            text = ours;
        }
        // A bare payload, or "channel=..." (perhaps with "&number=1&notify=1") on its own.
        extras = TakeExtras(text.TrimStart('#', '?'), out var rest);
        if (TakeParam(rest, out var p, out _)) return p;
        return extras.Any ? null : text.TrimStart('#');

        static bool SaysAdd(string[] parts) => parts is [_, var query] && query.Split('&').Contains($"{AddParam}=true", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Takes every <c>notify</c>, <c>number</c> and <c>history</c> out of the parameters.</summary>
    private static Extras TakeExtras(string parameters, out string rest)
    {
        var notify = TakeAll(parameters, NotifyParam, out rest);
        var number = TakeAll(rest, NumberParam, out rest);
        var history = TakeAll(rest, HistoryParam, out rest);
        return new Extras(notify, number, history);
    }

    /// <summary>Takes every <c>{name}=value</c> out of the parameters and returns the first value (maybe empty), or null when there is none.</summary>
    private static string? TakeAll(string parameters, string name, out string rest)
    {
        rest = parameters;
        string? value = null;
        var kept = new List<string>();
        foreach (var part in parameters.Split('&'))
        {
            var eq = part.IndexOf('=');
            var key = eq >= 0 ? part[..eq] : part;
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) kept.Add(part);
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
}
