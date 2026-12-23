using System.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// The public half of a Direct channel (docs/conversation-modes-plan.md §5.2). Every member's app makes the channel's keys for
/// <c>web/</c> from its name and PSK (the web app's <c>DirectChannelKeys</c>); a server only ever sees the <b>channel id</b>, the
/// Ed25519 public signing key as 64 lower-case hex, and what that key signed. Nothing here takes a PSK, a secret or a private key.
/// <list type="bullet">
/// <item>Member certificate: over <see cref="MemberLabel"/> ‖ the member's identity public key (32). It names one identity, and
/// the session or token proves which identity shows it, so a copied one is worth nothing. The label is its own: a certificate of
/// the channel's Broadcast side (<see cref="ChannelSignature"/>) is worth nothing here, and the other way round.</item>
/// <item>Text signature: on a Broadcast text, for Push. <see cref="ChannelSignature.VerifyText"/> with the channel id's key.</item>
/// </list>
/// </summary>
public static class DirectChannel
{
    /// <summary>HKDF info of the channel's secret, followed by the UTF-8 channel name.</summary>
    public const string SecretLabel = "relaymessenger/channel-secret/v1";

    /// <summary>HKDF info of the signing key's seed.</summary>
    public const string SignLabel = "relaymessenger/direct-channel-sign/v1";

    /// <summary>HKDF info of the sealing key.</summary>
    public const string SealLabel = "relaymessenger/direct-channel-seal/v1";

    /// <summary>What a member certificate's signed bytes start with.</summary>
    public const string MemberLabel = "relaymessenger/direct-channel-member/v1";

    /// <summary>The longest <see cref="MemberProof"/>: the channel id, a colon and the certificate.</summary>
    public const int MaxMemberProofLength = ChannelKeyId.Length + 1 + ChannelSignature.Base64Length;

    /// <summary>The bytes a member certificate signs. Throws for a key that is not 32 bytes.</summary>
    public static byte[] MemberMessage(ReadOnlySpan<byte> memberKey)
    {
        if (memberKey.Length != ChannelSignature.PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(memberKey));
        return [.. Encoding.UTF8.GetBytes(MemberLabel), .. memberKey];
    }

    /// <summary>True when <paramref name="certificate"/> is this channel's member certificate for <paramref name="memberKey"/>. Never throws.</summary>
    public static bool VerifyMember(string? channelId, ReadOnlySpan<byte> memberKey, ReadOnlySpan<byte> certificate)
        => memberKey.Length == ChannelSignature.PublicKeyLength
           && ChannelKeyId.TryGetPublicKey(channelId, out var channelKey)
           && ChannelSignature.Verify(channelKey, MemberMessage(memberKey), certificate);

    /// <summary>
    /// What an app shows the relay on SUBSCRIBE for one channel (<see cref="RelayProtocol.MemberProofProperty"/>):
    /// <c>{channel id}:{certificate, base64}</c>.
    /// </summary>
    public static string MemberProof(string channelId, ReadOnlySpan<byte> certificate) => $"{channelId}:{Convert.ToBase64String(certificate)}";

    /// <summary>Reads a <see cref="MemberProof"/>: its form only, nothing is verified. Never throws.</summary>
    public static bool TryParseMemberProof(string? text, out string channelId, out byte[] certificate)
    {
        channelId = "";
        certificate = [];
        if (text is not { Length: MaxMemberProofLength } || text[ChannelKeyId.Length] != ':' || !ChannelKeyId.IsValid(text[..ChannelKeyId.Length])) return false;
        if (!ChannelSignature.TryDecode(text[(ChannelKeyId.Length + 1)..], out certificate)) return false;
        channelId = text[..ChannelKeyId.Length];
        return true;
    }
}
