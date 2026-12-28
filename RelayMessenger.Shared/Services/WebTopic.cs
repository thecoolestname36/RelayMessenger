namespace RelayMessenger.Shared.Services;

/// <summary>
/// The topic of everything on <c>web/</c>, <c>web/1/{scope}/{kind}/{address}/{from}</c> (docs/conversation-modes-plan.md §5.3). The
/// one place that knows this form; the relay, Relay Services and the web app all go through it.
/// <list type="bullet">
/// <item><see cref="Message"/> (<c>dm</c>): a message between two people. The address is the recipient's X25519 public key.</item>
/// <item><see cref="Channel"/> (<c>ch</c>): a Direct channel. The address is the channel id (<see cref="DirectChannel"/>).</item>
/// </list>
/// <c>from</c> is always the last level and always the sender's proven key. Keys are whole, 64 lower-case hex digits, never node
/// numbers (a second key with the same number can be made). The scope is a word in every topic and filter, so a filter of one scope
/// never matches a topic of the other. The kinds of each scope are listed here and nowhere else: nothing unknown parses, so nothing
/// unknown passes the relay.
/// </summary>
public sealed record WebTopic
{
    public const string Prefix = "web/";
    public const string Version = "web/1/";

    /// <summary>Scope of a message between two people (unicast).</summary>
    public const string Message = "dm";
    /// <summary>Scope of a Direct channel (multicast).</summary>
    public const string Channel = "ch";

    public const string Text = "text";
    /// <summary>"These texts of yours are here" (docs/dm-confirmation-plan.md). Messages only: a channel has no single recipient.</summary>
    public const string Ack = "ack";
    /// <summary>An emoji reaction to a message of the conversation, as Meshtastic's (docs/reactions-plan.md). Never alerts.</summary>
    public const string React = "react";
    /// <summary>A member's position in a Direct channel. Never alerts.</summary>
    public const string Position = "pos";
    /// <summary>A pin on the map, Meshtastic's waypoint. Never alerts.</summary>
    public const string Pin = "pin";
    /// <summary>
    /// Meshtastic's own <c>User</c> message, byte for byte. In a channel an announce; between two people the question who the other
    /// is (empty) and its answer. Never alerts.
    /// </summary>
    public const string NodeInfo = "nodeinfo";

    /// <summary>
    /// A member made a link to the channel whose history begins here (docs/history-link-plan.md). The members see it as a line in the thread; its
    /// time is the one History signs for the link (<see cref="HistoryStamp"/>). Channels only. Never alerts.
    /// </summary>
    public const string Share = "share";

    private static readonly string[] MessageKinds = [Text, Ack, React, Pin, NodeInfo];
    private static readonly string[] ChannelKinds = [Text, React, Position, Pin, NodeInfo, Share];

    private const int KeyHexLength = 64;

    private WebTopic(string scope, string kind, string address, string from) => (Scope, Kind, Address, From) = (scope, kind, address, from);

    /// <summary><see cref="Message"/> or <see cref="Channel"/>.</summary>
    public string Scope { get; }
    public string Kind { get; }
    /// <summary>The recipient's public key, or the channel id: 64 lower-case hex digits.</summary>
    public string Address { get; }
    /// <summary>The sender's public key, 64 lower-case hex digits.</summary>
    public string From { get; }

    /// <summary>A message between two people; false for a Direct channel.</summary>
    public bool IsMessage => Scope == Message;

    public byte[] AddressKey => Convert.FromHexString(Address);
    public byte[] FromKey => Convert.FromHexString(From);
    /// <summary>The recipient's node number. Only a message has a recipient: throws for a channel.</summary>
    public uint ToNode => IsMessage ? MeshNodeNumber.FromPublicKey(AddressKey) : throw new InvalidOperationException("A channel has no recipient.");
    public uint FromNode => MeshNodeNumber.FromPublicKey(FromKey);

    /// <summary>The topic string.</summary>
    public string Topic => $"{Version}{Scope}/{Kind}/{Address}/{From}";

    /// <summary>The scopes there are.</summary>
    public static IReadOnlyList<string> Scopes { get; } = [Message, Channel];

    /// <summary>The kinds of a scope; none for an unknown one.</summary>
    public static IReadOnlyList<string> KindsOf(string? scope) => scope switch { Message => MessageKinds, Channel => ChannelKinds, _ => [] };

    public static bool IsKnown(string? scope, string? kind) => kind is not null && KindsOf(scope).Contains(kind);

    /// <summary>The filter for the messages sent to this key, <c>web/1/dm/+/{key}/+</c>.</summary>
    public static string ToMeFilter(ReadOnlySpan<byte> key) => $"{Version}{Message}/+/{Hex(key)}/+";

    /// <summary>The filter for the messages this key sends (its other devices), <c>web/1/dm/+/+/{key}</c>.</summary>
    public static string FromMeFilter(ReadOnlySpan<byte> key) => $"{Version}{Message}/+/+/{Hex(key)}";

    /// <summary>The filter for everything in one Direct channel, <c>web/1/ch/+/{channel}/+</c>. Throws for a malformed channel id.</summary>
    public static string ChannelFilter(string channelId)
        => IsKeyHex(channelId) ? $"{Version}{Channel}/+/{channelId}/+" : throw new ArgumentException("Not a channel id.", nameof(channelId));

    /// <summary>The channel a <see cref="ChannelFilter"/> names; false for any other filter, a wildcard in the channel's place included.</summary>
    public static bool TryParseChannelFilter(string? filter, out string channelId)
    {
        channelId = "";
        var parts = filter?.Split('/') ?? [];
        if (parts.Length != 6 || !IsKeyHex(parts[4]) || filter != ChannelFilter(parts[4])) return false;
        channelId = parts[4];
        return true;
    }

    /// <summary>The filter a service account subscribes to for one kind of one scope, <c>web/1/{scope}/{kind}/#</c>. Throws for an unknown one.</summary>
    public static string ServiceFilter(string scope, string kind)
        => IsKnown(scope, kind) ? $"{Version}{scope}/{kind}/#" : throw new ArgumentException("Unknown scope or kind.", nameof(kind));

    /// <summary>True for exactly a <see cref="ServiceFilter"/>.</summary>
    public static bool IsServiceFilter(string? filter)
        => filter is not null && Scopes.Any(scope => KindsOf(scope).Any(kind => filter == ServiceFilter(scope, kind)));

    /// <summary>The topic of a message. Throws for a kind a message does not have, a key that is not 32 bytes, or <c>to</c> = <c>from</c>.</summary>
    public static WebTopic ForMessage(string kind, ReadOnlySpan<byte> to, ReadOnlySpan<byte> from)
    {
        if (!IsKnown(Message, kind)) throw new ArgumentException("Unknown kind.", nameof(kind));
        var toHex = Hex(to);
        var fromHex = Hex(from);
        if (toHex == fromHex) throw new ArgumentException("A message is between two keys.", nameof(from));
        return new WebTopic(Message, kind, toHex, fromHex);
    }

    /// <summary>A topic in a Direct channel. Throws for a kind a channel does not have, a malformed channel id or a key that is not 32 bytes.</summary>
    public static WebTopic ForChannel(string kind, string channelId, ReadOnlySpan<byte> from)
    {
        if (!IsKnown(Channel, kind)) throw new ArgumentException("Unknown kind.", nameof(kind));
        if (!IsKeyHex(channelId)) throw new ArgumentException("Not a channel id.", nameof(channelId));
        return new WebTopic(Channel, kind, channelId, Hex(from));
    }

    /// <summary>The exact form only; false for anything else, and never throws.</summary>
    public static bool TryParse(string? topic, out WebTopic parsed)
    {
        parsed = null!;
        if (topic is null) return false;
        var parts = topic.Split('/');
        if (parts.Length != 6 || parts[0] != "web" || parts[1] != "1" || !IsKnown(parts[2], parts[3]) ||
            !IsKeyHex(parts[4]) || !IsKeyHex(parts[5]) || (parts[2] == Message && parts[4] == parts[5])) return false;
        parsed = new WebTopic(parts[2], parts[3], parts[4], parts[5]);
        return true;
    }

    private static string Hex(ReadOnlySpan<byte> key)
    {
        if (key.Length != RelayIdentityProof.KeyLength) throw new ArgumentException("A key is 32 bytes.", nameof(key));
        return Convert.ToHexStringLower(key);
    }

    private static bool IsKeyHex(string? s)
    {
        if (s is not { Length: KeyHexLength }) return false;
        foreach (var c in s)
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        return true;
    }
}
