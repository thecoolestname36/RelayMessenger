using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services.Direct;

/// <summary>Why a link was not read.</summary>
public enum ContactLinkError
{
    NotAContactLink,
    Damaged,
    WrongNode,
}

/// <summary>What a read link holds. <paramref name="Token"/> is null when the link had none or a bad one: it still opens the DM.</summary>
public sealed record ContactLinkData(uint Node, byte[] Key, string LongName, string ShortName, byte[]? Token);

/// <summary>
/// Contact links (docs/direct-delivery-plan.md, Link and QR code): <c>{baseUri}#dm=&lt;SharedContact, base64url&gt;&amp;t=&lt;token, base64url&gt;</c>.
/// The payload is a Meshtastic <c>SharedContact</c> as in the Meshtastic apps' contact links. It stands in the fragment, so
/// it never reaches the web host. Meshtastic's own contact links are not read.
/// </summary>
public static class ContactLink
{
    public const string Param = "dm";
    public const string TokenParam = "t";
    public const int TokenLength = 16;

    /// <summary>Longer input is refused unread.</summary>
    public const int MaxInputLength = 2048;

    public static string ShareUrl(string baseUri, MeshIdentity identity, ReadOnlySpan<byte> token)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentNullException.ThrowIfNull(identity);
        var root = baseUri.Split('#', 2)[0].Split('?', 2)[0];
        return $"{root}#{Param}={Encode(identity)}&{TokenParam}={ToBase64Url(token)}";
    }

    /// <summary>The base64url <c>SharedContact</c> of this identity.</summary>
    public static string Encode(MeshIdentity identity)
    {
        var contact = new SharedContact
        {
            NodeNum = identity.NodeNum,
            User = new User
            {
                Id = identity.UserId,
                LongName = identity.LongName,
                ShortName = identity.ShortName,
                PublicKey = ByteString.CopyFrom(identity.PublicKey),
            },
        };
        return ToBase64Url(contact.ToByteArray());
    }

    /// <summary>
    /// Takes a contact link out of the address the app was opened with: <c>dm</c> and <c>t</c> from the fragment, so a reload
    /// does not offer it again. <paramref name="clean"/> is the address without them; <paramref name="link"/> is
    /// <c>dm=...&amp;t=...</c> as <see cref="TryParse"/> reads it. A <c>t</c> without a <c>dm</c> is taken too and does not parse.
    /// </summary>
    public static bool TryTakeFromUri(string uri, out string link, out string clean)
    {
        link = string.Empty;
        clean = uri;
        if (string.IsNullOrEmpty(uri)) return false;
        var hash = uri.IndexOf('#');
        if (hash < 0) return false;

        string? payload = null, token = null;
        var kept = new List<string>();
        foreach (var part in uri[(hash + 1)..].Split('&'))
        {
            var eq = part.IndexOf('=');
            var name = eq >= 0 ? part[..eq] : part;
            var value = eq >= 0 ? Uri.UnescapeDataString(part[(eq + 1)..]) : string.Empty;
            if (string.Equals(name, Param, StringComparison.OrdinalIgnoreCase)) payload ??= value;
            else if (string.Equals(name, TokenParam, StringComparison.OrdinalIgnoreCase)) token ??= value;
            else if (part.Length > 0) kept.Add(part);
        }
        if (payload is null && token is null) return false;

        link = (payload is null ? string.Empty : $"{Param}={Uri.EscapeDataString(payload)}")
            + (token is null ? string.Empty : $"{(payload is null ? "" : "&")}{TokenParam}={Uri.EscapeDataString(token)}");
        clean = uri[..hash] + (kept.Count > 0 ? "#" + string.Join('&', kept) : string.Empty);
        return true;
    }

    /// <summary>
    /// Reads a link: our link as an address, or <c>dm=...&amp;t=...</c>. Refused: over 2,048 characters or anything that is not
    /// ours (a Meshtastic contact link too), a payload that is damaged or has no 32-byte key, and a node number that is not
    /// the key's or not usable.
    /// </summary>
    public static bool TryParse(string? input, out ContactLinkData? contact, out ContactLinkError error)
    {
        contact = null;
        error = ContactLinkError.NotAContactLink;
        var text = input?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.Length > MaxInputLength) return false;

        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (!TryTakeFromUri(text, out text, out _)) return false;
        }
        else text = text.TrimStart('#', '?');

        string? payload = null, token = null;
        foreach (var part in text.Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq < 0) continue;
            var name = part[..eq];
            var value = Uri.UnescapeDataString(part[(eq + 1)..]);
            if (string.Equals(name, Param, StringComparison.OrdinalIgnoreCase)) payload ??= value;
            else if (string.Equals(name, TokenParam, StringComparison.OrdinalIgnoreCase)) token ??= value;
        }
        if (string.IsNullOrEmpty(payload)) return false;

        SharedContact shared;
        try { shared = SharedContact.Parser.ParseFrom(FromBase64Url(payload)); }
        catch (Exception ex) when (ex is FormatException or InvalidProtocolBufferException)
        {
            error = ContactLinkError.Damaged;
            return false;
        }
        if (shared.User is not { } user || user.PublicKey.Length != RelayIdentityProof.KeyLength)
        {
            error = ContactLinkError.Damaged;
            return false;
        }
        var key = user.PublicKey.ToByteArray();
        if (shared.NodeNum != MeshNodeNumber.FromPublicKey(key) || !MeshNodeNumber.IsUsable(shared.NodeNum))
        {
            error = ContactLinkError.WrongNode;
            return false;
        }
        contact = new ContactLinkData(shared.NodeNum, key, user.LongName, user.ShortName, ParseToken(token));
        return true;
    }

    /// <summary>Equal in constant time; different lengths are not equal.</summary>
    public static bool TokensEqual(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);

    private static byte[]? ParseToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { return FromBase64Url(text) is { Length: TokenLength } token ? token : null; }
        catch (FormatException) { return null; }
    }

    internal static string ToBase64Url(ReadOnlySpan<byte> bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromBase64Url(string s)
    {
        var b = s.Trim().Replace('-', '+').Replace('_', '/').Replace(' ', '+').TrimEnd('=');
        b += (b.Length % 4) switch { 2 => "==", 3 => "=", 1 => throw new FormatException("Bad base64 length."), _ => "" };
        return Convert.FromBase64String(b);
    }
}

/// <summary>What opening a link did. <see cref="Opened"/>: <see cref="ContactOpenResult.Peer"/> is the DM to open.</summary>
public enum ContactOutcome
{
    Opened,
    /// <summary>The user's own link: nothing happens.</summary>
    OwnLink,
    NotAContactLink,
    Damaged,
    WrongNode,
    /// <summary>The link's key differs from the one on record for that node: refused (shown as a key mismatch).</summary>
    KeyDiffers,
}

public readonly record struct ContactOpenResult(ContactOutcome Outcome, uint? Peer = null);

/// <summary>
/// Opens a contact link read from the address, "Join link" or a message. Publishes nothing: the first Direct text is the
/// user's to write. The user-facing sentences belong to the views.
/// </summary>
public sealed class ContactLinks(NodeService nodes, MeshIdentityService identity, DeliveryModeService delivery)
{
    /// <param name="relayNowMs">The relay's current time: the person is seen on the web app from now, when not already.</param>
    public async Task<ContactOpenResult> OpenAsync(string? input, long relayNowMs)
    {
        if (!ContactLink.TryParse(input, out var contact, out var error))
            return new ContactOpenResult(error switch
            {
                ContactLinkError.Damaged => ContactOutcome.Damaged,
                ContactLinkError.WrongNode => ContactOutcome.WrongNode,
                _ => ContactOutcome.NotAContactLink,
            });
        var own = await identity.GetAsync().ConfigureAwait(false);
        if (contact!.Node == own.NodeNum || contact.Key.AsSpan().SequenceEqual(own.PublicKey))
            return new ContactOpenResult(ContactOutcome.OwnLink);
        if (!nodes.RecordContact(contact.Node, contact.Key, contact.LongName, contact.ShortName, relayNowMs))
            return new ContactOpenResult(ContactOutcome.KeyDiffers);
        nodes.NoteSeenOnWeb(contact.Node, contact.Key, relayNowMs);
        await delivery.MarkLinkOpenedAsync(contact.Node, contact.Token).ConfigureAwait(false);
        return new ContactOpenResult(ContactOutcome.Opened, contact.Node);
    }
}
