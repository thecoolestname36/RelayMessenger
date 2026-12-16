using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Macs;
using Org.BouncyCastle.Crypto.Parameters;

namespace RelayMessenger.Shared;

/// <summary>
/// The push service's channel proofs (docs/push-notifications-poc-plan.md): that a browser holds a channel's PSK, and the
/// format of the channel's ApiKey (the notifications key carried in invite links). BouncyCastle only, so the web client
/// computes the same thing in the browser.
/// </summary>
public static class PushProof
{
    public const int Length = 32;
    public const int MinKeyLength = 16;
    public const int MaxKeyLength = 64;

    /// <summary><c>HMAC-SHA256(expandedPsk, challenge ‖ UTF-8 channel name)</c>.</summary>
    public static byte[] Compute(ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> challenge, string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        var hmac = new HMac(new Sha256Digest());
        hmac.Init(new KeyParameter(expandedPsk.ToArray()));
        hmac.BlockUpdate(challenge.ToArray(), 0, challenge.Length);
        var name = Encoding.UTF8.GetBytes(channelName);
        hmac.BlockUpdate(name, 0, name.Length);
        var output = new byte[Length];
        hmac.DoFinal(output, 0);
        return output;
    }

    /// <summary>Constant-time check; false for an empty PSK (an unencrypted channel proves nothing) or a wrong length.</summary>
    public static bool Verify(ReadOnlySpan<byte> expandedPsk, ReadOnlySpan<byte> challenge, string channelName, ReadOnlySpan<byte> proof)
        => expandedPsk.Length > 0 && proof.Length == Length &&
           CryptographicOperations.FixedTimeEquals(Compute(expandedPsk, challenge, channelName), proof);

    /// <summary>16 to 64 base64url characters (<c>A-Z a-z 0-9 - _</c>): what an ApiKey may look like, on the service and in a link.</summary>
    public static bool IsValidKey(string? key)
        => key is { Length: >= MinKeyLength and <= MaxKeyLength } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
