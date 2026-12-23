using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// What a channel's keys sign, and the checks (docs/no-server-keys-plan.md §2.2, §2.3). Ed25519 (RFC 8032,
/// BouncyCastle); only the labels and the signed fields are ours. Nothing here takes a PSK or a private half: signing is the
/// web app's (<c>ChannelSigner</c>, <c>DirectChannelKeys</c>), a server only verifies.
/// <list type="bullet">
/// <item>Text signature: over <see cref="TextLabel"/> ‖ sender's identity public key (32) ‖ packet id (u32 LE) ‖ UTF-8
/// channel name, made with the signing key behind the channel id (<see cref="DirectChannel"/>). Rides on a web app's Broadcast
/// channel text as the <c>app-sig</c> header (<see cref="AppHeaders"/>).</item>
/// <item>Member certificate of a channel's Broadcast side (<c>ch:</c>): over <see cref="MemberLabel"/> ‖ the member's identity
/// public key (32) ‖ UTF-8 channel name, made with the key in that id. Names one identity, so only that identity's token can use it.</item>
/// </list>
/// Signatures travel as standard base64, <see cref="Base64Length"/> characters. The checks never throw for bad input; the
/// message builders throw for a key that is not 32 bytes or a null name.
/// </summary>
public static class ChannelSignature
{
    public const string TextLabel = "relaymessenger/channel-text/v1";
    public const string MemberLabel = "relaymessenger/channel-member/v1";

    /// <summary>An Ed25519 or X25519 public key, bytes.</summary>
    public const int PublicKeyLength = 32;

    /// <summary>An Ed25519 signature, bytes.</summary>
    public const int Length = 64;

    /// <summary>A signature as standard base64, characters.</summary>
    public const int Base64Length = 88;

    /// <summary>A valid Ed25519 public key: on the curve, in the prime-order subgroup (<c>ValidatePublicKeyFull</c>). False for 64 zeros and low-order points.</summary>
    public static bool IsValidPublicKey(ReadOnlySpan<byte> key)
        => key.Length == PublicKeyLength && Ed25519.ValidatePublicKeyFull(key.ToArray(), 0);

    /// <summary>The bytes a text signature signs.</summary>
    public static byte[] TextMessage(ReadOnlySpan<byte> senderKey, uint packetId, string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        if (senderKey.Length != PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(senderKey));
        var label = Encoding.UTF8.GetBytes(TextLabel);
        var name = Encoding.UTF8.GetBytes(channelName);
        var message = new byte[label.Length + PublicKeyLength + 4 + name.Length];
        label.CopyTo(message, 0);
        senderKey.CopyTo(message.AsSpan(label.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(label.Length + PublicKeyLength), packetId);
        name.CopyTo(message, label.Length + PublicKeyLength + 4);
        return message;
    }

    /// <summary>The bytes a member certificate signs.</summary>
    public static byte[] MemberMessage(ReadOnlySpan<byte> memberKey, string channelName)
    {
        ArgumentNullException.ThrowIfNull(channelName);
        if (memberKey.Length != PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(memberKey));
        var label = Encoding.UTF8.GetBytes(MemberLabel);
        var name = Encoding.UTF8.GetBytes(channelName);
        var message = new byte[label.Length + PublicKeyLength + name.Length];
        label.CopyTo(message, 0);
        memberKey.CopyTo(message.AsSpan(label.Length));
        name.CopyTo(message, label.Length + PublicKeyLength);
        return message;
    }

    /// <summary>True when <paramref name="signature"/> is the text signature of the key behind a channel id for this sender, packet and channel name.</summary>
    public static bool VerifyText(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> senderKey, uint packetId, string? channelName, ReadOnlySpan<byte> signature)
        => channelName is not null && senderKey.Length == PublicKeyLength
           && Verify(publicKey, TextMessage(senderKey, packetId, channelName), signature);

    /// <summary>True when <paramref name="signature"/> is the channel key's member certificate for this member and channel name.</summary>
    public static bool VerifyMember(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> memberKey, string? channelName, ReadOnlySpan<byte> signature)
        => channelName is not null && memberKey.Length == PublicKeyLength
           && Verify(publicKey, MemberMessage(memberKey, channelName), signature);

    /// <summary>Decodes a signature from standard base64: false unless it is exactly <see cref="Length"/> bytes. Never throws.</summary>
    public static bool TryDecode(string? base64, out byte[] signature)
    {
        signature = [];
        if (base64 is not { Length: Base64Length }) return false;
        var buffer = new byte[Length + 2];
        if (!Convert.TryFromBase64String(base64, buffer, out var written) || written != Length) return false;
        signature = buffer[..Length];
        return true;
    }

    internal static bool Verify(ReadOnlySpan<byte> publicKey, byte[] message, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != Length || !IsValidPublicKey(publicKey)) return false;
        try { return Ed25519.Verify(signature.ToArray(), 0, publicKey.ToArray(), 0, message, 0, message.Length); }
        catch (ArgumentException) { return false; }
    }
}
