using System.Security.Cryptography;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>
/// A channel as a web app holds it: a name and a PSK (never sent anywhere), the ids of its two sides and the certificates it can sign.
/// <see cref="Id"/>, <see cref="Certificate"/> and <see cref="Proof"/> are its Broadcast side's.
/// </summary>
internal sealed class TestChannel
{
    private readonly ChannelSigningKey _key;
    private readonly DirectChannelKey _direct;

    public TestChannel(string name)
    {
        var psk = RandomNumberGenerator.GetBytes(16);
        Name = name;
        _key = ChannelSigner.Derive(psk)!;
        _direct = DirectChannelKeys.Derive(name, psk);
        Id = KeyedConversationId.Channel(name, 0x42, _key.KeyId);
        DirectId = KeyedConversationId.DirectChannel(_direct.ChannelId);
    }

    public string Name { get; }

    public KeyedConversationId Id { get; }

    /// <summary>The member certificate of <paramref name="member"/> (base64), as the web app makes it.</summary>
    public string Certificate(TestIdentity member) => Convert.ToBase64String(ChannelSigner.SignMember(_key, member.PublicKey, Name));

    public ConversationProof Proof(TestIdentity member) => new(Id.ToString(), Certificate(member));

    public KeyedConversationId DirectId { get; }

    public string DirectCertificate(TestIdentity member) => Convert.ToBase64String(DirectChannelKeys.SignMember(_direct, member.PublicKey));

    public ConversationProof DirectProof(TestIdentity member) => new(DirectId.ToString(), DirectCertificate(member));
}
