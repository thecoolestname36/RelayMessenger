using System.Text;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// A channel link that gives history (docs/history-link-plan.md), the half a server sees. The app that makes one makes an Ed25519 key pair
/// for it. The private half is in the link and nowhere else. The public half goes with the <see cref="WebTopic.Share"/> the app sends in the
/// channel, as the header <see cref="AppHeaders.Link"/>, which only a service account is handed. So the relay has proven who made the
/// link and that they are in the channel, History has the time, and no member can make the link again from what they see.
/// <para>
/// Whoever joins signs their own identity key with the private half, and History serves them the channel from the stamp on. The signature
/// names the channel and one identity, and the token proves which identity shows it, so a copied one is worth nothing.
/// </para>
/// </summary>
public static class HistoryLink
{
    /// <summary>What the signed bytes start with.</summary>
    public const string Label = "relaymessenger/history-link/v1";

    /// <summary>The bytes the link's private half signs: <see cref="Label"/> ‖ the channel id's key (32) ‖ the member's identity public key (32). Throws for a malformed channel id or key.</summary>
    public static byte[] Message(string channelId, ReadOnlySpan<byte> memberKey)
    {
        if (!ChannelKeyId.TryGetPublicKey(channelId, out var channelKey)) throw new ArgumentException("Not a channel id.", nameof(channelId));
        if (memberKey.Length != ChannelSignature.PublicKeyLength) throw new ArgumentException("A public key is 32 bytes.", nameof(memberKey));
        return [.. Encoding.UTF8.GetBytes(Label), .. channelKey, .. memberKey];
    }

    /// <summary>True when <paramref name="signature"/> is this link's for <paramref name="memberKey"/> in the channel. <paramref name="link"/>: its public key, 64 lower-case hex. Never throws.</summary>
    public static bool Verify(string? link, string? channelId, ReadOnlySpan<byte> memberKey, ReadOnlySpan<byte> signature)
        => memberKey.Length == ChannelSignature.PublicKeyLength
           && ChannelKeyId.TryGetPublicKey(link, out var linkKey)
           && ChannelKeyId.TryGetPublicKey(channelId, out _)
           && ChannelSignature.Verify(linkKey, Message(channelId!, memberKey), signature);
}
