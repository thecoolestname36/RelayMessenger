using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Mesh;

/// <summary>
/// The key pair of one channel link that gives history (<see cref="HistoryLink"/>, docs/history-link-plan.md). The private half is in the link
/// and, on the device of whoever joined with it, until the server has taken it; it is never sent. Like <see cref="DirectChannelKeys"/> it
/// uses only BouncyCastle and <c>Shared</c>, so a server <b>test</b> project can link this file.
/// </summary>
public sealed class HistoryLinkKey
{
    private readonly byte[] _seed;
    private readonly byte[] _publicKey = new byte[Ed25519.PublicKeySize];

    private HistoryLinkKey(byte[] seed)
    {
        _seed = seed;
        Ed25519.GeneratePublicKey(seed, 0, _publicKey, 0);
        Id = ChannelKeyId.FromPublicKey(_publicKey);
    }

    /// <summary>A new link's.</summary>
    public static HistoryLinkKey New() => new(RandomNumberGenerator.GetBytes(Ed25519.SecretKeySize));

    /// <summary>Reads the private half as a link has it: false unless it is exactly 32 bytes in base64url. Never throws.</summary>
    public static bool TryParse(string? text, out HistoryLinkKey key)
    {
        key = null!;
        if (text is not { Length: TextLength }) return false;
        try
        {
            var seed = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + "=");
            if (seed.Length != Ed25519.SecretKeySize) return false;
            key = new HistoryLinkKey(seed);
            return true;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>32 bytes in base64url without padding.</summary>
    public const int TextLength = 43;

    /// <summary>The private half, for the link and nothing else.</summary>
    public string Text => Convert.ToBase64String(_seed).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The public half as 64 lower-case hex: how the servers name the link.</summary>
    public string Id { get; }

    /// <summary>What shows that <paramref name="memberKey"/>, an identity public key, has the link to this channel (64 bytes).</summary>
    public byte[] Sign(string channelId, ReadOnlySpan<byte> memberKey)
    {
        var message = HistoryLink.Message(channelId, memberKey);
        var signature = new byte[Ed25519.SignatureSize];
        Ed25519.Sign(_seed, 0, _publicKey, 0, message, 0, message.Length, signature, 0);
        return signature;
    }
}
