namespace RelayMessenger.Shared.Services;

/// <summary>
/// The app headers (docs/no-server-keys-plan.md §2.4): MQTT 5 user properties a web app puts on a publish to say what a service
/// cannot read in it. The payload is untouched. The relay keeps them only from a proven web session, only on the topics they belong
/// on, at most one each and within its longest length, and hands them to service accounts only. A radio speaks MQTT 3.1.1 and can
/// neither send nor receive one.
/// <list type="bullet">
/// <item><see cref="Kind"/> (<see cref="KindText"/>): on every text a web app sends on <c>msh/</c>, channel or PKI.</item>
/// <item><see cref="Channel"/> and <see cref="Signature"/>: on channel texts only (not on <c>PKI</c>).</item>
/// <item><see cref="To"/>: on every PKI packet a web app sends (only on <c>PKI</c>).</item>
/// <item><see cref="Link"/>: on a <see cref="WebTopic.Share"/>, the only one on <c>web/</c>.</item>
/// </list>
/// None on a channel's other packets, on a text that is sent again on Broadcast after it went Direct (it has alerted already), or on
/// anything else on <c>web/</c>, where a text needs none: only a member can publish there. A channel without a key has them as any other.
/// </summary>
public static class AppHeaders
{
    /// <summary>Prefix of every app header; the relay drops each one toward every session but a service account.</summary>
    public const string Prefix = "app-";

    /// <summary>What the packet is: <see cref="KindText"/>.</summary>
    public const string Kind = "app-kind";

    /// <summary>A channel text's channel id (<see cref="DirectChannel"/>, 64 hex): Push knows a channel by this one id, on both ways.</summary>
    public const string Channel = "app-chan";

    /// <summary>A channel text's text signature, made with the key behind <see cref="Channel"/> (<see cref="ChannelSignature.VerifyText"/>), standard base64.</summary>
    public const string Signature = "app-sig";

    /// <summary>A PKI packet's recipient identity <b>public</b> key, 64 lower-case hex.</summary>
    public const string To = "app-to";

    /// <summary>The <b>public</b> key of the link a member made (<see cref="HistoryLink"/>), 64 lower-case hex.</summary>
    public const string Link = "app-link";

    /// <summary>The value of <see cref="Kind"/> for a text.</summary>
    public const string KindText = "text";

    public const int MaxKindLength = 16;
    public const int MaxChannelLength = ChannelKeyId.Length;
    public const int MaxSignatureLength = ChannelSignature.Base64Length;
    public const int MaxToLength = 64;
    public const int MaxLinkLength = ChannelKeyId.Length;

    /// <summary>True for a property name with the app prefix (<see cref="Prefix"/>).</summary>
    public static bool IsAppOwned(string? name) => name is not null && name.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The longest value of a known app header; null for any other name.</summary>
    public static int? MaxLengthOf(string? name) => name switch
    {
        Kind => MaxKindLength,
        Channel => MaxChannelLength,
        Signature => MaxSignatureLength,
        To => MaxToLength,
        Link => MaxLinkLength,
        _ => null,
    };
}
