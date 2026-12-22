using System.Security.Cryptography;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.UnitTests;

/// <summary>A channel as a web app holds it: a name and a PSK (never sent anywhere), its id and the certificates it can sign.</summary>
internal sealed class TestChannel
{
    private readonly ChannelSigningKey _key;

    public TestChannel(string name)
    {
        Name = name;
        _key = ChannelSigner.Derive(RandomNumberGenerator.GetBytes(16))!;
        Id = KeyedConversationId.Channel(name, 0x42, _key.KeyId);
    }

    public string Name { get; }

    public KeyedConversationId Id { get; }

    /// <summary>The member certificate of <paramref name="member"/> (base64), as the web app makes it.</summary>
    public string Certificate(TestIdentity member) => Convert.ToBase64String(ChannelSigner.SignMember(_key, member.PublicKey, Name));

    public ConversationProof Proof(TestIdentity member) => new(Id.ToString(), Certificate(member));
}
