using System.Security.Cryptography;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>
/// Signs from when somebody is served a channel (<see cref="HistoryStamp"/>, docs/history-link-plan.md) and recognises its own signature. That is all
/// there is: no list of members and none of links. A channel is named by its Direct side and is one with both its sides.
/// <para>
/// The MAC is made over the kind, the time, the channel and, for a member's, their identity key. So a stamp says nothing about another channel, a
/// member's nothing for another person, and nobody moves its time.
/// </para>
/// </summary>
public sealed class HistoryStamps
{
    /// <summary>What the server's secret for this is derived with (<c>IServerSecrets</c>).</summary>
    public const string Label = "relaymessenger/history-stamp/v1";

    private readonly byte[] _secret;

    public HistoryStamps(byte[] secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length < 32) throw new ArgumentException("The secret is at least 32 bytes.", nameof(secret));
        _secret = secret;
    }

    /// <summary>This member is served the channel after <paramref name="afterMs"/>.</summary>
    public HistoryStamp ForMember(KeyedConversationId channel, ReadOnlySpan<byte> member, long afterMs)
    {
        if (member.Length != ChannelSignature.PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(member));
        return HistoryStamp.Of(false, afterMs, Mac(channel, false, afterMs, member));
    }

    /// <summary>Whoever has the link is served the channel after <paramref name="afterMs"/>.</summary>
    public HistoryStamp ForLink(KeyedConversationId channel, long afterMs) => HistoryStamp.Of(true, afterMs, Mac(channel, true, afterMs, []));

    /// <summary>After what time this stamp lets this member read the channel; null when it is none of ours, another member's or another channel's. Never throws.</summary>
    public long? Read(KeyedConversationId channel, ReadOnlySpan<byte> member, string? text)
        => HistoryStamp.TryParse(text, out var stamp)
           && CryptographicOperations.FixedTimeEquals(stamp.Mac(), Mac(channel, stamp.ForAnyone, stamp.AfterMs, stamp.ForAnyone ? [] : member))
            ? stamp.AfterMs : null;

    private byte[] Mac(KeyedConversationId channel, bool forAnyone, long afterMs, ReadOnlySpan<byte> member)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (channel.ChannelId is not { } id) throw new ArgumentException("A channel is named by its Direct side.", nameof(channel));
        byte[] signed = [.. HistoryStamp.Head(forAnyone, afterMs), .. Convert.FromHexString(id), .. member];
        return HMACSHA256.HashData(_secret, signed)[..HistoryStamp.MacLength];
    }
}
