using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A channel PSK sealed to a one-time server key for a push lease (docs/relay-services-plan.md §2 Push, "The PSK is sealed
/// to a one-time server key"). One type for both sides, so the client and Push use the same bytes. BouncyCastle only, so
/// the web client computes it in the browser.
/// <list type="number">
/// <item>The client takes a fresh <c>/auth/challenge</c>: <see cref="RelayIdentityProof.ChallengeLength"/> bytes, the
/// server's one-time X25519 public key (32) ‖ a nonce (32). Push re-derives the one-time private key from the challenge id.</item>
/// <item><see cref="Seal"/> makes a fresh client X25519 pair <b>per call</b>, agrees a secret with the server key, and derives
/// an AES-256 key with HKDF-SHA256 (salt = the challenge nonce, info = <see cref="Info"/>).</item>
/// <item>AES-CCM (16-byte tag) with a random 13-byte nonce sent with it; associated data = UTF-8 conversation id ‖ 0x00 ‖
/// the uploader's identity public key (32), so a sealed key is bound to its channel and uploader.</item>
/// </list>
/// Box layout: nonce (13) ‖ ciphertext ‖ tag (16). The plaintext is the PSK as the channel holds it (1, 16 or 32 bytes);
/// Push expands it and checks it against the conversation id.
/// </summary>
public static class SealedPsk
{
    /// <summary>HKDF info: the label that keeps this key apart from any other use of the same secret.</summary>
    public const string Info = "relaymessenger/psk-seal/v1";

    public const int KeyLength = 32;
    public const int NonceLength = 13;
    public const int TagLength = 16;

    /// <summary>The longest box accepted (a 32-byte PSK).</summary>
    public const int MaxBoxLength = NonceLength + 32 + TagLength;

    /// <summary>
    /// Seals <paramref name="psk"/> for the server that issued <paramref name="challenge"/>. Returns the client's one-time
    /// public key (32) and the box. Throws for a PSK that is not 1, 16 or 32 bytes, or a malformed challenge.
    /// </summary>
    public static (byte[] ClientPublicKey, byte[] Box) Seal(ReadOnlySpan<byte> challenge, string conversation,
        ReadOnlySpan<byte> uploaderPublicKey, ReadOnlySpan<byte> psk)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        if (challenge.Length != RelayIdentityProof.ChallengeLength) throw new ArgumentException("Malformed challenge.", nameof(challenge));
        if (uploaderPublicKey.Length != RelayIdentityProof.KeyLength) throw new ArgumentException("Public key must be 32 bytes.", nameof(uploaderPublicKey));
        if (psk.Length is not (1 or 16 or 32)) throw new ArgumentException("A PSK is 1, 16 or 32 bytes.", nameof(psk));

        var clientPrivate = new byte[KeyLength];
        RandomNumberGenerator.Fill(clientPrivate);
        var clientPublic = new byte[KeyLength];
        X25519.ScalarMultBase(clientPrivate, 0, clientPublic, 0);
        var key = DeriveKey(clientPrivate, challenge[..KeyLength], challenge[KeyLength..])
                  ?? throw new ArgumentException("The challenge's key is not usable.", nameof(challenge));

        var box = new byte[NonceLength + psk.Length + TagLength];
        RandomNumberGenerator.Fill(box.AsSpan(0, NonceLength));
        var ccm = Cipher(true, key, box.AsSpan(0, NonceLength), conversation, uploaderPublicKey);
        var input = psk.ToArray();
        var written = ccm.ProcessBytes(input, 0, input.Length, box, NonceLength);
        ccm.DoFinal(box, NonceLength + written);
        return (clientPublic, box);
    }

    /// <summary>
    /// Opens a box sealed by <see cref="Seal"/> with the one-time private key of <paramref name="challenge"/>. Null when it
    /// does not open (wrong key, conversation, uploader or challenge, or a changed box); never throws for bad input.
    /// </summary>
    public static byte[]? Open(ReadOnlySpan<byte> oneTimePrivateKey, ReadOnlySpan<byte> challenge, string conversation,
        ReadOnlySpan<byte> uploaderPublicKey, ReadOnlySpan<byte> clientPublicKey, ReadOnlySpan<byte> box)
    {
        if (conversation is null || oneTimePrivateKey.Length != KeyLength || challenge.Length != RelayIdentityProof.ChallengeLength ||
            uploaderPublicKey.Length != RelayIdentityProof.KeyLength || clientPublicKey.Length != KeyLength ||
            box.Length <= NonceLength + TagLength || box.Length > MaxBoxLength) return null;
        var key = DeriveKey(oneTimePrivateKey, clientPublicKey, challenge[KeyLength..]);
        if (key is null) return null;
        try
        {
            var ccm = Cipher(false, key, box[..NonceLength], conversation, uploaderPublicKey);
            var input = box[NonceLength..].ToArray();
            var output = new byte[ccm.GetOutputSize(input.Length)];
            var written = ccm.ProcessBytes(input, 0, input.Length, output, 0);
            written += ccm.DoFinal(output, written);
            return output.AsSpan(0, written).ToArray();
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException) { return null; }
    }

    private static byte[]? DeriveKey(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> salt)
    {
        var secret = new byte[KeyLength];
        // False for a low-order public key (an all-zero secret would seal to a known key).
        if (!X25519.CalculateAgreement(privateKey.ToArray(), 0, publicKey.ToArray(), 0, secret, 0)) return null;
        var hkdf = new HkdfBytesGenerator(new Sha256Digest());
        hkdf.Init(new HkdfParameters(secret, salt.ToArray(), Encoding.UTF8.GetBytes(Info)));
        var key = new byte[KeyLength];
        hkdf.GenerateBytes(key, 0, key.Length);
        return key;
    }

    private static CcmBlockCipher Cipher(bool encrypt, byte[] key, ReadOnlySpan<byte> nonce, string conversation, ReadOnlySpan<byte> uploader)
    {
        var conversationBytes = Encoding.UTF8.GetBytes(conversation);
        var associated = new byte[conversationBytes.Length + 1 + uploader.Length];
        conversationBytes.CopyTo(associated, 0);
        uploader.CopyTo(associated.AsSpan(conversationBytes.Length + 1));
        var ccm = new CcmBlockCipher(new AesEngine());
        ccm.Init(encrypt, new AeadParameters(new KeyParameter(key), TagLength * 8, nonce.ToArray(), associated));
        return ccm;
    }
}
