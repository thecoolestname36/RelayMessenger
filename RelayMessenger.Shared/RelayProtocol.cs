namespace RelayMessenger.Shared;

/// <summary>
/// The relay contract shared by the server and the web client: publish rate limits and the identity check.
/// <para>
/// Rate limits: the web client paces itself to one publish every <see cref="ClientSendInterval"/> (1 s) and queues
/// anything faster. The relay allows a web client <see cref="WebClientPublishesPerSecond"/> on average with a burst of
/// <see cref="WebClientBurst"/>; a client that goes over is disconnected (MQTT 5 reason 0x96, "message rate too high")
/// and the publish is dropped. The client's pace matches the relay's average, and the burst absorbs network jitter
/// (two paced sends arriving close together), while a misbehaving client is cut off. Devices (radios that passed the radio
/// login) have no limit: they are relayed exactly as they send, and LoRa airtime already limits a real radio.
/// </para>
/// </summary>
public static class RelayProtocol
{
    /// <summary>The web client sends at most one publish per this interval (texts, positions, NodeInfo alike).</summary>
    public static readonly TimeSpan ClientSendInterval = TimeSpan.FromSeconds(1);

    /// <summary>Average publishes per second the relay allows a web client before disconnecting it.</summary>
    public const double WebClientPublishesPerSecond = 1;

    /// <summary>Publishes a web client may send back to back before the average applies.</summary>
    public const int WebClientBurst = 3;

    /// <summary>
    /// CONNACK user property: the shortest average interval between publishes, in ms, that the relay accepts from this
    /// client. A client never sends faster than the larger of this and <see cref="ClientSendInterval"/>.
    /// </summary>
    public const string RateIntervalProperty = "rate-interval-ms";

    /// <summary>
    /// The auth method of Relay Services, on the relay's endpoint for them alone: the same proof as a web client's
    /// (<see cref="RelayIdentityProof"/>), of the one key in the relay's settings.
    /// </summary>
    public const string ServiceAuthMethod = "relay-services-x25519";

    /// <summary>
    /// Every web session's MQTT client id starts with this, and no login's (radio, service account) may: the two can then
    /// never name each other's session, which MQTT would let a CONNECT take over or resume by its client id.
    /// </summary>
    public const string WebClientIdPrefix = "web-";

    /// <summary>CONNACK user property: how many publishes in a row the relay accepts from this client.</summary>
    public const string RateBurstProperty = "rate-burst";

    /// <summary>
    /// <c>web/</c> (Direct messages) has its own budget, counted apart from <c>msh/</c>: the same numbers, so a Direct text
    /// and a mesh packet never wait for each other. Average publishes per second the relay allows before disconnecting.
    /// </summary>
    public const double WebDirectPublishesPerSecond = 1;

    /// <summary>Publishes on <c>web/</c> a client may send back to back before the average applies.</summary>
    public const int WebDirectBurst = 3;

    /// <summary>CONNACK user property: the shortest average interval between <c>web/</c> publishes, in ms (as <see cref="RateIntervalProperty"/>).</summary>
    public const string WebRateIntervalProperty = "web-rate-interval-ms";

    /// <summary>CONNACK user property: how many <c>web/</c> publishes in a row the relay accepts (as <see cref="RateBurstProperty"/>).</summary>
    public const string WebRateBurstProperty = "web-rate-burst";

    /// <summary>
    /// CONNACK user property of a web session: <c>1</c> when its key is proven, else <c>0</c>. A failed proof does not refuse
    /// the connection, and the relay closes an unproven session that subscribes to <c>web/</c>, so the app subscribes only
    /// after <c>1</c>.
    /// </summary>
    public const string WebDmProperty = "web-dm";

    // ---- Direct channels (docs/conversation-modes-plan.md §5.1, §5.4) ----

    /// <summary>
    /// SUBSCRIBE user property, one for each channel of the packet: a <c>DirectChannel.MemberProof</c>, <c>{channel id}:{member certificate}</c>.
    /// It must be made for the session's own proven key, or the relay closes the connection. It is never sent back.
    /// </summary>
    public const string MemberProofProperty = "member-proof";

    /// <summary>CONNACK user property of a web session: how many Direct channels it may hold. The app never asks for one more.</summary>
    public const string WebChannelsProperty = "web-channels";

    /// <summary>The value of <see cref="WebChannelsProperty"/>.</summary>
    public const int MaxWebChannels = 50;

    // ---- Broadcast approval (docs/approvals-contract.md §2) ----

    /// <summary>
    /// CONNACK user property of a web session: <c>1</c> on a relay that has Relay Services registered, whether it is up or not, so
    /// Broadcast needs an admin's approval. Absent on a relay alone.
    /// </summary>
    public const string BroadcastApprovalProperty = "broadcast-approval";

    /// <summary>
    /// PUBACK user property of a refused Broadcast (<c>NotAuthorized</c>): why, <see cref="BroadcastNotApproved"/> or
    /// <see cref="BroadcastUnchecked"/>. Every other refusal carries none, and only this one lets a text go Direct instead.
    /// </summary>
    public const string BroadcastRefusalProperty = "broadcast";

    /// <summary><see cref="BroadcastRefusalProperty"/>: no admin has approved this channel or conversation for Broadcast.</summary>
    public const string BroadcastNotApproved = "not-approved";

    /// <summary><see cref="BroadcastRefusalProperty"/>: Relay Services gave no answer, so nobody could check.</summary>
    public const string BroadcastUnchecked = "unchecked";

    // ---- Identity check ----

    /// <summary>
    /// MQTT 5 enhanced-authentication method our web client always sends. CONNECT data = the public key (32) alone; the
    /// relay derives the node from it (<see cref="MeshNodeNumber.FromPublicKey"/>), answers with an AUTH challenge and the client proves its key (see <see cref="RelayIdentityProof"/>).
    /// A connection on the WebSocket without this method and without the radio login is refused.
    /// </summary>
    public const string AuthMethod = "relay-x25519";
}
