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
    /// Every web session's MQTT client id starts with this, and no login's (radio, service account) may: the two can then
    /// never name each other's session, which MQTT would let a CONNECT take over or resume by its client id.
    /// </summary>
    public const string WebClientIdPrefix = "web-";

    /// <summary>CONNACK user property: how many publishes in a row the relay accepts from this client.</summary>
    public const string RateBurstProperty = "rate-burst";

    // ---- Identity check ----

    /// <summary>
    /// MQTT 5 enhanced-authentication method our web client always sends. CONNECT data = the public key (32) alone; the
    /// relay derives the node from it (<see cref="MeshNodeNumber.FromPublicKey"/>), answers with an AUTH challenge and the client proves its key (see <see cref="RelayIdentityProof"/>).
    /// A connection on the WebSocket without this method and without the radio login is refused.
    /// </summary>
    public const string AuthMethod = "relay-x25519";
}
