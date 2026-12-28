using System.Security.Cryptography;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.UnitTests;

/// <summary>A channel as a web app holds it: a name and a PSK (never sent anywhere), the ids of its two sides and the certificates it can sign.</summary>
internal sealed class TestChannel
{
    private readonly ChannelSigningKey? _broadcast;
    private readonly DirectChannelKey _direct;

    /// <summary>A channel on a random key, or on <paramref name="psk"/> (expanded; empty: a channel with no key).</summary>
    public TestChannel(string name, byte[]? psk = null)
    {
        psk ??= RandomNumberGenerator.GetBytes(16);
        Name = name;
        _broadcast = ChannelSigner.Derive(psk);
        _direct = DirectChannelKeys.Derive(name, psk);
        Broadcast = ChannelSigner.ConversationId(name, psk).ToString();
        Direct = KeyedConversationId.DirectChannel(_direct.ChannelId).ToString();
        Made[Direct] = Thumbprint;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Made = new();

    /// <summary>What an app says of the other side of a channel it names by its Direct side alone; null for anything else.</summary>
    public static string? ThumbprintFor(ConversationProof[] sides) => sides is [{ } only] ? Made.GetValueOrDefault(only.Id) : null;

    /// <summary>The thumbprint of its Broadcast side.</summary>
    public string Thumbprint => KeyedConversationId.TryParse(Broadcast, out var id) ? ChannelThumbprint.Of(id) : throw new InvalidOperationException();

    public string Name { get; }

    /// <summary>The id of its Direct side, <c>dc:…</c>.</summary>
    public string Direct { get; }

    /// <summary>The id of its Broadcast side, <c>ch:…</c>.</summary>
    public string Broadcast { get; }

    public byte Hash => KeyedConversationId.TryParse(Broadcast, out var id) ? id.ChannelHash : throw new InvalidOperationException();

    /// <summary>The Direct side with the certificate of <paramref name="member"/>, as the web app shows it.</summary>
    public ConversationProof DirectProof(TestIdentity member) => new(Direct, Convert.ToBase64String(DirectChannelKeys.SignMember(_direct, member.PublicKey)));

    /// <summary>The Broadcast side with the certificate of <paramref name="member"/>; without one when the channel has no key.</summary>
    public ConversationProof BroadcastProof(TestIdentity member)
        => new(Broadcast, _broadcast is null ? null : Convert.ToBase64String(ChannelSigner.SignMember(_broadcast, member.PublicKey, Name)));

    public ConversationProof[] BothSides(TestIdentity member) => [DirectProof(member), BroadcastProof(member)];
}
