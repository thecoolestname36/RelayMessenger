using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MQTTnet.Exceptions;
using MQTTnet.Packets;
using MQTTnet.Protocol;
using MQTTnet.Server;
using MQTTnet.Server.EnhancedAuthentication;
using RelayMessenger.Server.Relay.Access;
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
    /// <summary>How long the identity check waits for the client's AUTH answer before treating the session as unproven.</summary>
    private static readonly TimeSpan IdentityAnswerTimeout = TimeSpan.FromSeconds(10);

    public static void Attach(MqttServer server, PublishRateLimiter limiter, RelayAuthOptions auth, RelayClock clock, int devicePort, ILogger logger)
    {
        var services = auth.ValidateServices(logger); // throws: a service named like the device login stops start-up
        var serviceClients = new ConcurrentDictionary<string, byte>();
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
                    logger.LogInformation("Refused device connection {Client} from {Remote}: bad username or password (username '{User}').", e.ClientId, e.RemoteEndPoint, e.UserName);
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }
                if (IsWebClientId(e.ClientId) || await IsHeldByAnotherAsync(server, e.ClientId, login, e.UserName, null))
                {
                    RefuseClientId(e, logger);
                    return;
                }
                // Stored only for a connection that passed its login.
                e.SessionItems[ClientKinds.SessionKey] = login;
                e.SessionItems[ClientKinds.LoginKey] = e.UserName;
                if (login == ClientKind.Service) serviceClients[e.ClientId] = 0;
                AddServerTime(e, clock);
                return; // a device: no publish limit, no rate properties (logged-in radios are relayed as they send)
            }

            // The WebSocket endpoint: only our web client (auth method, no username) gets in. MQTT 3.1.1 has no auth
            // method, so a 3.1.1 connection without a username is refused too. Chosen reason: BadAuthenticationMethod
            // for both "no method" and "unknown method".
            if (e.AuthenticationMethod != RelayProtocol.AuthMethod)
            {
                logger.LogInformation("Refused connection {Client} from {Remote}: no login and no/unknown authentication method.", e.ClientId, e.RemoteEndPoint);
                e.ReasonCode = MqttConnectReasonCode.BadAuthenticationMethod;
                return;
            }

            // RADIO SAFETY: MQTT lets a CONNECT take over, and with clean start off resume, the session of the client id it
            // names, with everything stored for it: a web client naming a radio's id (a radio's id is its node id, in every
            // topic) would be relayed as that radio. So a web session never has a login's client id, nor a login a web one.
            if (!IsWebClientId(e.ClientId))
            {
                RefuseClientId(e, logger);
                return;
            }

            var identity = await CheckIdentityAsync(e, logger);
            if (await IsHeldByAnotherAsync(server, e.ClientId, ClientKind.Web, null, identity))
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
            if (!string.IsNullOrEmpty(args.ClientId) && !string.Equals(ClientKinds.LoginOf(args.SessionItems), args.UserName ?? "", StringComparison.Ordinal))
            {
                args.ProcessPublish = false;
                args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized;
                logger.LogWarning("Client {Client} holds a session made with another login; its publish is dropped and it is disconnected.", args.ClientId);
                Disconnect(server, args.ClientId, MqttDisconnectReasonCode.NotAuthorized, "Not authorized", logger);
                return Task.CompletedTask;
            }

            // A service account never publishes, on either listener, nor through a Will message (MQTTnet dispatches a Will
            // through this interceptor with the session's items). A publishing account would reach radios.
            if (!TopicAcl.MayPublish(kind, RelayIdentities.Get(args.SessionItems), topic, args.ApplicationMessage.Payload.Length))
            {
                args.ProcessPublish = false;
                args.Response.ReasonCode = MqttPubAckReasonCode.NotAuthorized; // a refused publish is never acknowledged as accepted
                logger.LogWarning("Blocked unauthorized publish attempt by {Kind} {Client} on topic: {Topic}", kind, args.ClientId, topic);
                return Task.CompletedTask;
            }

            // RADIO SAFETY: never keep a retained message. The broker would hand it to every later subscriber, e.g. a
            // radio when it next connects, putting an old packet on the air. Live delivery is unchanged.
            args.ApplicationMessage.Retain = false;

            var decision = limiter.Check(args.ClientId, kind, TopicAcl.IsWebNamespace(topic));
            if (decision == PublishRateLimiter.Decision.Allowed)
            {
                if (kind == ClientKind.Web)
                {
                    // A web client sends mesh packets as QoS 1, to know that we have them. That is between it and us: radios
                    // subscribe with QoS 1, and nothing may wait for (or be repeated to) a radio, so it goes on as QoS 0.
                    args.ApplicationMessage.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
                    // RADIO SAFETY: a packet sent again because our acknowledgment got lost is acknowledged, but not passed on again.
                    if (!forwarded.TryAdd(topic, args.ApplicationMessage.Payload))
                    {
                        args.ProcessPublish = false;
                        logger.LogDebug("Client {Client} sent a packet again that was already passed on.", args.ClientId);
                        return Task.CompletedTask;
                    }
                }
                if (!string.IsNullOrEmpty(args.ClientId)) RelayStamp.Apply(args, clock); // server-injected publishes carry no client
                return Task.CompletedTask;
            }

            args.ProcessPublish = false; // dropped: not delivered
            args.Response.ReasonCode = MqttPubAckReasonCode.QuotaExceeded; // so the client knows this one did not get through
            if (decision == PublishRateLimiter.Decision.ExceededFirstTime)
            {
                logger.LogWarning("Client {Client} exceeded its publish rate limit; disconnecting it.", args.ClientId);
                Disconnect(server, args.ClientId, MqttDisconnectReasonCode.MessageRateTooHigh, "Message rate too high", logger);
            }
            return Task.CompletedTask;
        };

        // Nobody may subscribe outside msh/, but for the web/ filters of a proven key (a service account: its two).
        server.InterceptingSubscriptionAsync += args =>
        {
            var topic = args.TopicFilter?.Topic;
            if (!TopicAcl.MaySubscribe(ClientKinds.Get(args.SessionItems), RelayIdentities.Get(args.SessionItems), topic))
            {
                logger.LogWarning("Blocked unauthorized subscription attempt on topic filter: {Topic}", topic);
                args.ProcessSubscription = false;
                args.CloseConnection = true;
            }
            return Task.CompletedTask;
        };

        // A publish nobody received is answered "no matching subscribers", which would tell a web session whether the
        // recipient's app is online. Both acknowledgments that can say it (QoS 1 and QoS 2) say success instead; the reason
        // code is the only thing MQTTnet puts in them that depends on the receivers.
        // The same hook takes the app headers off every publish going to a session that is not a service account: the packets
        // MQTTnet builds per receiver share one property list, so a receiver gets a new list, never an edited one.
        server.InterceptingOutboundPacketAsync += args =>
        {
            if (args.Packet is MqttPublishPacket { UserProperties: { Count: > 0 } props } publish && !serviceClients.ContainsKey(args.ClientId))
                publish.UserProperties = AppHeaderFilter.WithoutAppHeaders(props);
            if (ClientKinds.Get(args.SessionItems) != ClientKind.Web) return Task.CompletedTask;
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
        server.QueuedApplicationMessageOverwrittenAsync += args =>
        {
            if (serviceClients.ContainsKey(args.ReceiverClientId))
                logger.LogWarning("The queue of service account session {Client} is full: the oldest queued message was overwritten (it is not catching up).", args.ReceiverClientId);
            return Task.CompletedTask;
        };

        server.ClientDisconnectedAsync += args =>
        {
            limiter.Remove(args.ClientId);
            serviceClients.TryRemove(args.ClientId, out _);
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
        logger.LogInformation("Refused connection {Client} from {Remote}: the client id is not its to use.", e.ClientId, e.RemoteEndPoint);
        e.ReasonCode = MqttConnectReasonCode.ClientIdentifierNotValid;
    }

    /// <summary>
    /// True when the client id names a live session that another kind of client, another login or (web) another key made: the
    /// CONNECT is then refused, where MQTT would cut that client off and, with clean start off, hand over its session. The
    /// same login, or the same proven key, may take its own id over (a radio whose link died reconnects under its node id).
    /// </summary>
    private static async Task<bool> IsHeldByAnotherAsync(MqttServer server, string clientId, ClientKind kind, string? login, RelayIdentity? identity)
    {
        System.Collections.IDictionary held;
        try { held = (await server.GetSessionAsync(clientId)).Items; }
        catch (InvalidOperationException) { return false; } // no session by that id
        if (ClientKinds.Get(held) != kind || !string.Equals(ClientKinds.LoginOf(held), login ?? "", StringComparison.Ordinal)) return true;
        if (kind != ClientKind.Web) return false;
        return !(identity is { Proven: true } && RelayIdentities.Get(held) is { Proven: true } owner && owner.PublicKey.AsSpan().SequenceEqual(identity.PublicKey));
    }

    /// <summary>MQTT 5 clients learn the relay's clock from the CONNACK, so their time handling does not depend on their own clock.</summary>
    private static void AddServerTime(ValidatingConnectionEventArgs e, RelayClock clock)
    {
        e.ResponseUserProperties ??= new List<MqttUserProperty>();
        e.ResponseUserProperties.Add(RelayWire.Property(RelayProperties.ServerTime, clock.Next()));
    }

    /// <summary>
    /// The identity check (MQTT 5 enhanced authentication, see <see cref="RelayIdentityProof"/>). A failed proof never
    /// refuses a connection: a malformed hello, a wrong or missing answer, or an exchange error gives an unproven session.
    /// Only a client that has gone away stops the connect (the exception propagates; nobody is left to answer). The relay
    /// challenges every key, so the answer reveals nothing.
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
            proven = result.AuthenticationData is { } answer && RelayIdentityProof.Verify(oneTimePrivateKey, publicKey, challenge, e.ClientId, answer);
        }
        catch (MqttCommunicationException) { throw; } // the client closed the connection
        catch (OperationCanceledException) when (!e.CancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Identity check for {Client} timed out; treating it as unproven.", e.ClientId);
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
