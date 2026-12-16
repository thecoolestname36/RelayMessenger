using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// Proof that a browser holds a channel's PSK, bound to its identity key (docs/relay-services-plan.md §2 Push, "Per-channel
/// ApiKey is removed"): <c>HMAC-SHA256(expanded PSK, label ‖ 0x00 ‖ challenge ‖ identity public key ‖ UTF-8 channel name)</c>.
/// The challenge is a fresh <c>/auth/challenge</c>; binding the identity key means a seen subscribe cannot be replayed under
/// another key. BouncyCastle only, so the web client computes it.
/// </summary>
public static class ChannelKeyProof
{
    public const int Length = 32;
    public const string Label = "relaymessenger/channel-proof/v1";

    public static byte[] Compute(ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> identityPublicKey, string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        var hmac = new HMac(new Sha256Digest());
        hmac.Init(new KeyParameter(expandedPsk.ToArray()));
        Update(hmac, Encoding.UTF8.GetBytes(Label));
        Update(hmac, [0]);
        Update(hmac, challenge);
        Update(hmac, identityPublicKey);
        Update(hmac, Encoding.UTF8.GetBytes(channelName));
        var output = new byte[Length];
        hmac.DoFinal(output, 0);
        return output;
    }

    /// <summary>Constant-time check; false for an empty PSK (a channel with no encryption proves nothing) or a wrong length.</summary>
    public static bool Verify(ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> challenge, ReadOnlySpan<byte> identityPublicKey,
        string channelName, ReadOnlySpan<byte> proof)
        => expandedPsk.Length > 0 && proof.Length == Length && channelName is not null &&
           CryptographicOperations.FixedTimeEquals(Compute(expandedPsk, challenge, identityPublicKey, channelName), proof);

    private static void Update(HMac hmac, ReadOnlySpan<byte> data)
    {
        var bytes = data.ToArray();
        hmac.BlockUpdate(bytes, 0, bytes.Length);
    }
}
