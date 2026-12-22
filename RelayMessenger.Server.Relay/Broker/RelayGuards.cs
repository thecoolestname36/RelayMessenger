using System.Security.Cryptography;
using System.Text;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using MQTTnet.Server.EnhancedAuthentication;
using RelayMessenger.Server.Relay.Access;
using RelayMessenger.Server.Relay.Hosting;
using RelayMessenger.Server.Relay.Settings;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.Broker;

/// <summary>
/// Connection and publish guards: who may connect (a service account, the radio login or our identity check), the topic
/// ACL (<c>msh/</c>, and <c>web/</c> for a proven key), the ban on publishing by service accounts, the web publish rate
/// limit, and the stamp every subscriber can trust (<see cref="RelayStamp"/>).
/// </summary>
public static class RelayGuards
{
    /// <summary>The most topic filters one web session holds; the app uses three. Each is matched against every publish.</summary>
    public const int MaxWebSubscriptions = 16;

    private const int MaxWebClientIdLength = 64;
    private const string SubscriptionsKey = "relay-subscriptions";

    /// <summary>How long the identity check waits for the client's AUTH answer before it gives the connection up.</summary>
    private static readonly TimeSpan IdentityAnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the relay waits for a CONNECT, and for a client to take a DISCONNECT when its session is taken over. That one
    /// holds the lock every connect needs, so MQTTnet's 100 s would let one dead link shut everybody out.
    /// </summary>
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(10);

    public static void Attach(MqttServer server, PublishRateLimiter limiter, RelayAuthOptions auth, RelayClock clock, int devicePort, ILogger logger)
    {
        var services = auth.ValidateServices(logger); // throws: a service named like the device login stops start-up
        logger.LogInformation("Relay service accounts loaded: {Count}.", services.Count);

        server.ValidatingConnectionAsync += async e =>
        {
            // Connection rules. A username means a radio or a service, wherever it connected: our web client never sends
            // one, and a radio never sends our auth method. Any auth method on a CONNECT that has a username is ignored,
            // so a login can never turn into a proven web session.
            var hasUser = !string.IsNullOrEmpty(e.UserName);
            if (hasUser || ClientKinds.IsDevicePort(e.ChannelAdapter, devicePort))
            {
                // Service accounts first (constant time over all of them), then the radio login. Without a configured
                // login nobody can connect this way (fail closed). Never log a password.
                ClientKind login;
                if (hasUser && MatchesService(services, e.UserName, e.RawPassword)) login = ClientKind.Service;
                else if (auth.Device.IsConfigured && hasUser && Matches(auth.Device, e.UserName, e.RawPassword)) login = ClientKind.Device;
                else
                {
                    logger.LogInformation("Refused device connection {Client} from {Remote}: bad username or password (username '{User}').", ForLog(e.ClientId), e.RemoteEndPoint, ForLog(e.UserName));
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }
                if (IsWebClientId(e.ClientId) || await IsHeldByAnotherLoginAsync(server, e.ClientId, login, e.UserName))
                {
                    RefuseClientId(e, logger);
                    return;
                }
                // Stored only for a connection that passed its login.
                e.SessionItems[ClientKinds.SessionKey] = login;
                e.SessionItems[ClientKinds.LoginKey] = e.UserName;
                AddServerTime(e, clock);
                return; // a device: no publish limit, no rate properties (logged-in radios are relayed as they send)
            }

            // The WebSocket endpoint: only our web client (auth method, no username) gets in. MQTT 3.1.1 has no auth
            // method, so a 3.1.1 connection without a username is refused too. Chosen reason: BadAuthenticationMethod
            // for both "no method" and "unknown method".
            if (e.AuthenticationMethod != RelayProtocol.AuthMethod)
            {
                logger.LogInformation("Refused connection {Client} from {Remote}: no login and no/unknown authentication method.", ForLog(e.ClientId), e.RemoteEndPoint);
                e.ReasonCode = MqttConnectReasonCode.BadAuthenticationMethod;
                return;
            }

            // RADIO SAFETY: MQTT lets a CONNECT take over, and with clean start off resume, the session of the client id it
            // names, with everything stored for it: a web client naming a radio's id (a radio's id is its node id, in every
            // topic) would be relayed as that radio. So a web session never has a login's client id, nor a login a web one.
            if (!IsWebClientId(e.ClientId) || e.ClientId.Length > MaxWebClientIdLength || !e.ClientId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                RefuseClientId(e, logger);
                return;
            }

            var identity = await CheckIdentityAsync(e, logger);
            // A live web session is taken over by nobody, its own key included: the app names each connection anew, and MQTTnet
            // waits for the old connection under the one lock every connect needs.
            if (await SessionAsync(server, e.ClientId) is not null)
            {
                RefuseClientId(e, logger);
                return;
            }
            e.SessionItems[ClientKinds.SessionKey] = ClientKind.Web;
            e.SessionItems[RelayIdentities.SessionKey] = identity;
            e.SessionItems[ClientKinds.LoginKey] = "";
            AddServerTime(e, clock);

            // A failed proof does not refuse the connection, so the client cannot otherwise know that web/ is open to it.
            e.ResponseUserProperties!.Add(RelayWire.Property(RelayProtocol.WebDmProperty, identity.Proven ? 1 : 0));

            // Tell the client the publish limits it is held to (web sessions only).
            if (limiter.Enabled)
            {
                var rule = limiter.WebRule;
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.RateIntervalProperty, PublishRateLimiter.IntervalMs(rule)));
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.RateBurstProperty, rule.Burst));
                var direct = limiter.WebDirectRule;
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.WebRateIntervalProperty, PublishRateLimiter.IntervalMs(direct)));
                e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.WebRateBurstProperty, direct.Burst));
            }
        };

        var forwarded = new ForwardedWebPackets();
        server.InterceptingPublishAsync += args =>
        {
            var topic = args.ApplicationMessage.Topic;
            var kind = ClientKinds.Get(args.SessionItems);

            // The kind belongs to the session, the login to this connection. They agree unless a connection came to hold a
            // session another one made (two CONNECTs for one client id crossing): nothing it sends is passed on.
            if (!string.Equals(ClientKinds.LoginOf(args.SessionItems), args.UserName ?? "", StringComparison.Ordinal))
            {
                args.ProcessPublish = false;
                args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
                logger.LogWarning("Client {Client} holds a session made with another login; its publish is dropped and it is disconnected.", args.ClientId);
                Disconnect(server, args.ClientId, MqttDisconnectReasonCode.NotAuthorized, "Not authorized", logger);
                return Task.CompletedTask;
            }

            // First the limit: a publish we refuse costs us as much as one we take.
            var decision = limiter.Check(args.ClientId, kind, TopicAcl.IsWebNamespace(topic));
            if (decision != PublishRateLimiter.Decision.Allowed)
            {
                args.ProcessPublish = false; // dropped: not delivered
                args.Response.ReasonCode = MqttPubAckReasonCode.QuotaExceeded; // so the client knows this one did not get through
                if (decision == PublishRateLimiter.Decision.ExceededFirstTime)
                {
                    logger.LogWarning("Client {Client} exceeded its publish rate limit; disconnecting it.", args.ClientId);
                    Disconnect(server, args.ClientId, MqttDisconnectReasonCode.MessageRateTooHigh, "Message rate too high", logger);
                }
                return Task.CompletedTask;
            }

            // A service account never publishes, on either listener, nor through a Will message (MQTTnet dispatches a Will
            // through this interceptor with the session's items). A publishing account would reach radios.
            if (!TopicAcl.MayPublish(kind, RelayIdentities.Get(args.SessionItems), topic, args.ApplicationMessage.Payload.Length))
            {
                args.ProcessPublish = false;
                args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized; // a refused publish is never acknowledged as accepted
                logger.LogWarning("Blocked unauthorized publish attempt by {Kind} {Client} on topic: {Topic} ({Length} bytes)", kind, args.ClientId, ForLog(topic), args.ApplicationMessage.Payload.Length);
                return Task.CompletedTask;
            }

            // RADIO SAFETY: never keep a retained message. The broker would hand it to every later subscriber, e.g. a
            // radio when it next connects, putting an old packet on the air. Live delivery is unchanged.
            args.ApplicationMessage.Retain = false;
            // RADIO SAFETY: a sender's QoS 1 is between it and us (it learns that we have the packet). Radios subscribe with QoS 1,
            // and nothing may wait for a radio or be handed to it again, so every packet goes on as QoS 0, and as a first copy:
            // receivers drop one that still carries the sender's duplicate flag.
            args.ApplicationMessage.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
            args.ApplicationMessage.Dup = false;

            // RADIO SAFETY: a packet a web client sends again because our acknowledgment got lost is acknowledged, but not passed on again.
            if (kind == ClientKind.Web && !forwarded.TryAdd(topic, args.ApplicationMessage.Payload))
            {
                args.ProcessPublish = false;
                logger.LogDebug("Client {Client} sent a packet again that was already passed on.", args.ClientId);
                return Task.CompletedTask;
            }
            RelayStamp.Apply(args, clock);
            return Task.CompletedTask;
        };

        // Nobody may subscribe outside msh/, but for the web/ filters of a proven key (a service account: its four).
        server.InterceptingSubscriptionAsync += args =>
        {
            var topic = args.TopicFilter?.Topic;
            var kind = ClientKinds.Get(args.SessionItems);
            var allowed = TopicAcl.MaySubscribe(kind, RelayIdentities.Get(args.SessionItems), topic);
            if (allowed && (kind != ClientKind.Web || SubscriptionsOf(args.SessionItems).TryHold(topic!))) return Task.CompletedTask;

            logger.LogWarning("Blocked a subscription of {Client} ({Why}): {Topic}", args.ClientId, allowed ? "too many" : "not authorized", ForLog(topic));
            args.ProcessSubscription = false;
            args.CloseConnection = true;
            return Task.CompletedTask;
        };
        server.InterceptingUnsubscriptionAsync += args =>
        {
            if (ClientKinds.Get(args.SessionItems) == ClientKind.Web) SubscriptionsOf(args.SessionItems).Release(args.Topic);
            return Task.CompletedTask;
        };

        // MQTTnet keeps every topic alias a client names (up to 64 KB each, 65,535 of them): we offer none in the CONNACK, so
        // one that comes anyway is a broken client.
        server.InterceptingInboundPacketAsync += args =>
        {
            if (args.Packet is not MqttPublishPacket { TopicAlias: > 0 }) return Task.CompletedTask;
            args.ProcessPacket = false;
            Disconnect(server, args.ClientId, MqttDisconnectReasonCode.TopicAliasInvalid, "Topic aliases are not supported", logger);
            return Task.CompletedTask;
        };

        // A publish nobody received is answered "no matching subscribers", which would tell a web session whether the
        // recipient's app is online. Both acknowledgments that can say it (QoS 1 and QoS 2) say success instead; the reason
        // code is the only thing MQTTnet puts in them that depends on the receivers.
        // The same hook takes the app headers off every publish going to a session that is not a service account: the packets
        // MQTTnet builds per receiver share one property list, so a receiver gets a new list, never an edited one.
        server.InterceptingOutboundPacketAsync += args =>
        {
            var kind = ClientKinds.Get(args.SessionItems);
            if (args.Packet is MqttPublishPacket { UserProperties: { Count: > 0 } props } publish && kind != ClientKind.Service)
                publish.UserProperties = AppHeaderFilter.WithoutAppHeaders(props);
            if (args.Packet is MqttConnAckPacket connack)
            {
                connack.TopicAliasMaximum = 0;
                connack.MaximumPacketSize = PacketSizeLimit.MaxPacketLength;
            }
            if (kind != ClientKind.Web) return Task.CompletedTask;
            switch (args.Packet)
            {
                case MqttPubAckPacket { ReasonCode: MqttPubAckReasonCode.NoMatchingSubscribers } ack:
                    ack.ReasonCode = MqttPubAckReasonCode.Success;
                    break;
                case MqttPubRecPacket { ReasonCode: MqttPubRecReasonCode.NoMatchingSubscribers } rec:
                    rec.ReasonCode = MqttPubRecReasonCode.Success;
                    break;
            }
            return Task.CompletedTask;
        };

        // A service account takes all of msh/#: a full queue drops the oldest message without a sound unless we log it.
        server.QueuedApplicationMessageOverwrittenAsync += async args =>
        {
            if (await SessionAsync(server, args.ReceiverClientId) is { } session && ClientKinds.Get(session.Items) == ClientKind.Service)
                logger.LogWarning("The queue of service account session {Client} is full: the oldest queued message was overwritten (it is not catching up).", args.ReceiverClientId);
        };

        server.ClientDisconnectedAsync += args =>
        {
            limiter.Remove(args.ClientId);
            return Task.CompletedTask;
        };
    }

    // Not awaited: this is called inside the client's own packet loop. (MQTTnet's StopAsync sends the MQTT 5 DISCONNECT with
    // the reason, then closes; for 3.1.1 clients it just closes.)
    private static void Disconnect(MqttServer server, string clientId, MqttDisconnectReasonCode reason, string text, ILogger logger)
        => _ = Task.Run(async () =>
        {
            try { await server.DisconnectClientAsync(clientId, new MqttServerClientDisconnectOptions { ReasonCode = reason, ReasonString = text }); }
            catch (Exception ex) { logger.LogDebug(ex, "Disconnecting {Client} failed (already gone?).", clientId); }
        });

    private static bool IsWebClientId(string? clientId)
        => clientId is not null && clientId.StartsWith(RelayProtocol.WebClientIdPrefix, StringComparison.Ordinal);

    private static void RefuseClientId(ValidatingConnectionEventArgs e, ILogger logger)
    {
        logger.LogInformation("Refused connection {Client} from {Remote}: the client id is not its to use.", ForLog(e.ClientId), e.RemoteEndPoint);
        e.ReasonCode = MqttConnectReasonCode.ClientIdentifierNotValid;
    }

    /// <summary>
    /// True when the client id names a live session that another kind of client or another login made: the CONNECT is then
    /// refused, where MQTT would cut that client off. The same login may take its own id over (a radio whose link died
    /// reconnects under its node id).
    /// </summary>
    private static async Task<bool> IsHeldByAnotherLoginAsync(MqttServer server, string clientId, ClientKind kind, string? login)
        => await SessionAsync(server, clientId) is { } held &&
           (ClientKinds.Get(held.Items) != kind || !string.Equals(ClientKinds.LoginOf(held.Items), login ?? "", StringComparison.Ordinal));

    /// <summary>The live session by that client id, or null.</summary>
    private static async Task<MqttSessionStatus?> SessionAsync(MqttServer server, string clientId)
    {
        try { return await server.GetSessionAsync(clientId); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The filters a web session holds, counted.</summary>
    private sealed class HeldSubscriptions
    {
        private readonly HashSet<string> _filters = new(StringComparer.Ordinal);
        public bool TryHold(string filter) { lock (_filters) return _filters.Contains(filter) || (_filters.Count < MaxWebSubscriptions && _filters.Add(filter)); }
        public void Release(string filter) { lock (_filters) _filters.Remove(filter); }
    }

    private static HeldSubscriptions SubscriptionsOf(System.Collections.IDictionary items)
    {
        if (items[SubscriptionsKey] is HeldSubscriptions held) return held;
        items[SubscriptionsKey] = held = new HeldSubscriptions();
        return held;
    }

    /// <summary>What a client named (a topic, an id) as it may stand in the log: short, and on one line.</summary>
    private static string ForLog(string? named)
        => string.Create(Math.Min(named?.Length ?? 0, 120), named, (to, from) =>
        {
            for (var i = 0; i < to.Length; i++) to[i] = char.IsControl(from![i]) ? '?' : from[i];
        });

    /// <summary>MQTT 5 clients learn the relay's clock from the CONNACK, so their time handling does not depend on their own clock.</summary>
    private static void AddServerTime(ValidatingConnectionEventArgs e, RelayClock clock)
    {
        e.ResponseUserProperties ??= new List<MqttUserProperty>();
        e.ResponseUserProperties.Add(RelayWire.Property(RelayProperties.ServerTime, clock.Next()));
    }

    /// <summary>
    /// The identity check (MQTT 5 enhanced authentication, see <see cref="RelayIdentityProof"/>). A failed proof never
    /// refuses a connection: a malformed hello, a wrong answer or an exchange error gives an unproven session. Only a client
    /// that has gone away or does not answer stops the connect (the exception propagates: MQTTnet closes the channel when a
    /// read on it is given up). The relay challenges every key, so the answer reveals nothing.
    /// <para>
    /// The session's node is never a claim: it is derived from the key (<see cref="MeshNodeNumber.FromPublicKey"/>, as
    /// Meshtastic firmware 2.8 numbers nodes), so a proven key always comes with its own node. A key whose number is
    /// reserved (no web client makes one) is unproven.
    /// </para>
    /// </summary>
    private static async Task<RelayIdentity> CheckIdentityAsync(ValidatingConnectionEventArgs e, ILogger logger)
    {
        if (!RelayIdentityProof.TryParseHello(e.AuthenticationData ?? [], out var publicKey))
            return new RelayIdentity([], 0);
        var node = MeshNodeNumber.FromPublicKey(publicKey);
        if (!MeshNodeNumber.IsUsable(node)) return new RelayIdentity(publicKey, node);

        var (oneTimePrivateKey, challenge) = RelayIdentityProof.CreateChallenge();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(e.CancellationToken);
        timeout.CancelAfter(IdentityAnswerTimeout);
        var proven = false;
        try
        {
            var result = await e.ExchangeEnhancedAuthenticationAsync(new ExchangeEnhancedAuthenticationOptions { AuthenticationData = challenge }, timeout.Token);
            proven = result.AuthenticationData is { } answer && RelayIdentityProof.Verify(RelayIdentityProof.LoginTo.Relay, oneTimePrivateKey, publicKey, challenge, e.ClientId, answer);
        }
        catch (MqttCommunicationException) { throw; } // the client closed the connection
        catch (OperationCanceledException) when (!e.CancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Identity check for {Client} timed out; closing the connection.", e.ClientId);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Identity check for {Client} failed; treating it as unproven.", e.ClientId);
        }
        finally { Array.Clear(oneTimePrivateKey); }

        return new RelayIdentity(publicKey, node, proven);
    }

    private static bool MatchesService(IReadOnlyList<ServiceAccountOptions> services, string? userName, byte[]? rawPassword)
    {
        var user = Encoding.UTF8.GetBytes(userName ?? "");
        var pass = rawPassword ?? [];
        var any = false;
        foreach (var account in services) // no short-circuit: the time does not tell which account exists
            any |= FixedTimeEquals(Encoding.UTF8.GetBytes(account.Username!), user) & FixedTimeEquals(Encoding.UTF8.GetBytes(account.Password!), pass);
        return any;
    }

    private static bool Matches(RelayDeviceAuthOptions expected, string? userName, byte[]? rawPassword)
    {
        var user = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Username!), Encoding.UTF8.GetBytes(userName ?? ""));
        var pass = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Password!), rawPassword ?? []);
        return user & pass; // no short-circuit
    }

    private static bool FixedTimeEquals(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
}
