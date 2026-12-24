using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace RelayMessenger.Shared;

/// <summary>
/// The relay identity check (MQTT 5 enhanced authentication, method <see cref="RelayProtocol.AuthMethod"/>): proves that a
/// web client holds the private key of its Meshtastic X25519 identity, without the key leaving the browser.
/// <list type="number">
/// <item>Client CONNECT data: <see cref="CreateHello"/> = public key (32). No node: the node is the key's
/// (<see cref="MeshNodeNumber.FromPublicKey"/>), so the relay derives it and there is no claim to check.</item>
/// <item>Relay AUTH: <see cref="CreateChallenge"/> = one-time public key (32) ‖ nonce (32). The relay keeps the one-time private key.</item>
/// <item>Client AUTH: <see cref="Answer"/> = HMAC-SHA256(X25519(identity private, one-time public), purpose label ‖ nonce ‖ client id).</item>
/// <item>Relay: <see cref="Verify"/> recomputes it with X25519(one-time private, identity public) and compares in constant time.</item>
/// </list>
/// Relay Services check the same key the same way over REST (<c>/auth/challenge</c>, <c>/auth/token</c>, with the challenge's id
/// for the client id), and Relay Services logs in to the relay this way, too, with one label for its MQTT sessions and one for the approval
/// question. The label says which login an answer is for (<see cref="LoginTo"/>), so nobody who hands on a challenge of one login can open another
/// one with the answer.
/// <para>BouncyCastle only (no platform crypto), so the client computes the same thing in the browser.</para>
/// </summary>
public static class RelayIdentityProof
{
    /// <summary>The login an answer is good for.</summary>
    public enum LoginTo
    {
        /// <summary>A web client at the relay.</summary>
        Relay,

        /// <summary>A web client at Relay Services.</summary>
        Services,

        /// <summary>Relay Services at the relay, for an MQTT session that reads.</summary>
        RelayAsServices,

        /// <summary>Relay Services at the relay, to be asked for approvals (<see cref="BroadcastCheck"/>). No MQTT session comes of it.</summary>
        RelayApproval,
    }

    private static byte[] Label(LoginTo login) => login switch
    {
        LoginTo.Relay => "relaymessenger login relay v1"u8.ToArray(),
        LoginTo.Services => "relaymessenger login services v1"u8.ToArray(),
        LoginTo.RelayAsServices => "relaymessenger login relay as services v1"u8.ToArray(),
        LoginTo.RelayApproval => "relaymessenger login relay approval v1"u8.ToArray(),
        _ => throw new ArgumentOutOfRangeException(nameof(login)),
    };

    public const int KeyLength = 32;
    public const int NonceLength = 32;
    public const int HelloLength = KeyLength;
    public const int ChallengeLength = KeyLength + NonceLength;
    public const int AnswerLength = 32;

    /// <summary>The public half of a private key.</summary>
    public static byte[] PublicKeyOf(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != KeyLength) throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey));
        var publicKey = new byte[KeyLength];
        X25519.ScalarMultBase(Clamp(privateKey), 0, publicKey, 0);
        return publicKey;
    }

    public static byte[] CreateHello(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != KeyLength) throw new ArgumentException("Public key must be 32 bytes.", nameof(publicKey));
        return publicKey.ToArray();
    }

    public static bool TryParseHello(ReadOnlySpan<byte> hello, out byte[] publicKey)
    {
        publicKey = hello.Length == HelloLength ? hello.ToArray() : [];
        return publicKey.Length == HelloLength;
    }

    /// <summary>A fresh challenge. Keep <c>OneTimePrivateKey</c> for <see cref="Verify"/>, then forget it.</summary>
    public static (byte[] OneTimePrivateKey, byte[] Challenge) CreateChallenge()
    {
        var priv = new byte[KeyLength];
        RandomNumberGenerator.Fill(priv);
        var challenge = new byte[ChallengeLength];
        X25519.ScalarMultBase(Clamp(priv), 0, challenge, 0);
        RandomNumberGenerator.Fill(challenge.AsSpan(KeyLength));
        return (priv, challenge);
    }

    /// <summary>The client's answer to <paramref name="challenge"/>; null if the challenge is malformed or degenerate.</summary>
    public static byte[]? Answer(LoginTo login, ReadOnlySpan<byte> identityPrivateKey, ReadOnlySpan<byte> challenge, string clientId)
    {
        if (identityPrivateKey.Length != KeyLength || challenge.Length != ChallengeLength) return null;
        var secret = Agree(identityPrivateKey, challenge[..KeyLength]);
        return secret is null ? null : Mac(login, secret, challenge[KeyLength..], clientId);
    }

    /// <summary>True when <paramref name="answer"/> proves the holder of <paramref name="identityPublicKey"/> answered this challenge for this login and this client.</summary>
    public static bool Verify(LoginTo login, ReadOnlySpan<byte> oneTimePrivateKey, ReadOnlySpan<byte> identityPublicKey, ReadOnlySpan<byte> challenge,
        string clientId, ReadOnlySpan<byte> answer)
    {
        if (oneTimePrivateKey.Length != KeyLength || identityPublicKey.Length != KeyLength || challenge.Length != ChallengeLength ||
            answer.Length != AnswerLength) return false;
        var secret = Agree(oneTimePrivateKey, identityPublicKey);
        if (secret is null) return false;
        var expected = Mac(login, secret, challenge[KeyLength..], clientId);
        return CryptographicOperations.FixedTimeEquals(expected, answer);
    }

    // X25519 clamps the scalar itself; clamping here as well keeps ScalarMultBase/CalculateAgreement consistent.
    private static byte[] Clamp(ReadOnlySpan<byte> priv)
    {
        var k = priv.ToArray();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
        return k;
    }

    private static byte[]? Agree(ReadOnlySpan<byte> priv, ReadOnlySpan<byte> pub)
    {
        var secret = new byte[KeyLength];
        // False for a low-order public key (all-zero shared secret): such a "proof" would prove nothing.
        return X25519.CalculateAgreement(Clamp(priv), 0, pub.ToArray(), 0, secret, 0) ? secret : null;
    }

    private static byte[] Mac(LoginTo login, byte[] secret, ReadOnlySpan<byte> nonce, string clientId)
    {
        var hmac = new HMac(new Sha256Digest());
        hmac.Init(new KeyParameter(secret));
        var label = Label(login);
        hmac.BlockUpdate(label, 0, label.Length); // the labels, the nonce and so where the id starts have fixed lengths
        hmac.BlockUpdate(nonce.ToArray(), 0, nonce.Length);
        var id = Encoding.UTF8.GetBytes(clientId ?? "");
        hmac.BlockUpdate(id, 0, id.Length);
        var output = new byte[AnswerLength];
        hmac.DoFinal(output, 0);
        return output;
    }
}
