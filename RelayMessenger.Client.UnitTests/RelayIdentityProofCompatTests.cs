using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The relay check must work with the key format this client really uses (Meshtastic X25519 keys from MeshCrypto).</summary>
public class RelayIdentityProofCompatTests
{
    [Fact]
    public void MeshCryptoKeys_AnswerAndVerify()
    {
        var (priv, pub) = MeshCrypto.GenerateKeyPair();
        var (oneTimePriv, challenge) = RelayIdentityProof.CreateChallenge();
        var answer = RelayIdentityProof.Answer(RelayIdentityProof.LoginTo.Relay, priv, challenge, "web-abc");

        Assert.NotNull(answer);
        Assert.True(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTimePriv, pub, challenge, "web-abc", answer!));
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTimePriv, pub, challenge, "web-other", answer!)); // bound to the client id
        var (_, otherPub) = MeshCrypto.GenerateKeyPair();
        Assert.False(RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTimePriv, otherPub, challenge, "web-abc", answer!)); // another key cannot be proved
    }

    [Fact]
    public void Hello_IsTheMeshPublicKey()
    {
        var (_, pub) = MeshCrypto.GenerateKeyPair();
        Assert.True(RelayIdentityProof.TryParseHello(RelayIdentityProof.CreateHello(pub), out var key));
        Assert.Equal(pub, key);
    }
}
