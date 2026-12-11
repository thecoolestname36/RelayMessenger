namespace RelayMessenger.Shared;

/// <summary>
/// The relay contract shared by the server and the web client: publish rate limits, the identity check and history on request.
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

    /// <summary>CONNACK user property: how many publishes in a row the relay accepts from this client.</summary>
    public const string RateBurstProperty = "rate-burst";

    // ---- Identity check and history on request (docs/history-plan.md). ----

    /// <summary>
    /// MQTT 5 enhanced-authentication method our web client always sends. CONNECT data = the public key (32) alone; the
    /// relay derives the node from it (<see cref="MeshNodeNumber.FromPublicKey"/>), answers with an AUTH challenge and the client proves its key (see <see cref="RelayIdentityProof"/>).
    /// A connection on the WebSocket without this method and without the radio login is refused.
    /// </summary>
    public const string AuthMethod = "relay-x25519";

    /// <summary>CONNACK user property: what the identity check proved, one of <see cref="RelayAccess"/>'s values.</summary>
    public const string AccessProperty = "relay-access";

    /// <summary>Web clients publish relay requests (JSON <see cref="RelayRequest"/>) here. Never forwarded; radios may not use it.</summary>
    public const string RequestTopic = "relay/req";

    /// <summary>
    /// Answers (JSON <see cref="RelayResponse"/>) are put straight into the asking session on this topic (no subscription;
    /// never published through the broker).
    /// </summary>
    public const string ResponseTopic = "relay/resp";

    /// <summary>A relay request larger than this (bytes) is refused.</summary>
    public const int MaxRequestBytes = 16 * 1024;

    /// <summary>User property on every CONNACK: the relay's clock, Unix ms.</summary>
    public const string ServerTimeProperty = "server-time-ms";

    /// <summary>User property on every mesh message the relay delivers (live and replayed): when it stored it, Unix ms.</summary>
    public const string RelayTimeProperty = "relay-time-ms";

    /// <summary>User property (value 1) marking a message as replayed history, not live.</summary>
    public const string ReplayFlagProperty = "relay-replay";

    // ---- History sync: holes streamed newest first (docs/history-sync-plan.md). ----

    /// <summary>User property on every CONNACK: when this relay process started, Unix ms. Nothing older is stored.</summary>
    public const string RelayEpochProperty = "relay-epoch-ms";

    /// <summary>
    /// User property on every streamed history packet: <c>{stream}:{hole}</c>, the client's stream and hole ids. A hole's
    /// progress moves only for packets tagged with it (see <see cref="HoleTag"/>).
    /// </summary>
    public const string HoleProperty = "relay-hole";

    /// <summary>The most unacknowledged history packets the relay keeps in flight per session (QoS 1).</summary>
    public const int HistoryWindow = 100;

    /// <summary>A stream with no acknowledgment for this long ends (<see cref="StreamEnds.Stalled"/>).</summary>
    public static readonly TimeSpan StreamStallTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Per-connection guard: history packets streamed may not exceed <see cref="GuardFactor"/> × what the relay stores
    /// for the set, plus <see cref="GuardPerRequest"/> per <c>history.stream</c> request. Over it: disconnect with MQTT 5
    /// reason 0x97 (quota exceeded).
    /// </summary>
    public const int GuardFactor = 3;

    /// <inheritdoc cref="GuardFactor"/>
    public const int GuardPerRequest = 100;

    /// <summary>The connect hole starts this long before the newest relay time heard, Unix ms.</summary>
    public const long HoleOverlapMs = 60_000;

    /// <summary>The most conversations one <c>history.set</c> may name.</summary>
    public const int MaxSyncConversations = 200;
}

/// <summary>The value of <see cref="RelayProtocol.HoleProperty"/>: <c>{stream}:{hole}</c>.</summary>
public static class HoleTag
{
    public static string Format(string stream, string hole) => $"{stream}:{hole}";

    /// <summary>Splits at the first colon; false when either part is empty.</summary>
    public static bool TryParse(string? tag, out string stream, out string hole)
    {
        stream = hole = "";
        var i = tag?.IndexOf(':') ?? -1;
        if (i <= 0 || i == tag!.Length - 1) return false;
        stream = tag[..i];
        hole = tag[(i + 1)..];
        return true;
    }
}
