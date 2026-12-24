using System.Buffers;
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
/// limit, the admin's approval of what a web app sends on <c>msh/</c> where Relay Services is registered
/// (<see cref="IBroadcastApproval"/>), and the stamp every subscriber can trust (<see cref="RelayStamp"/>).
/// </summary>
public static class RelayGuards
{
    /// <summary>
    /// The most topic filters one web session holds: one for each Direct channel (<see cref="RelayProtocol.MaxWebChannels"/>), and the
    /// app uses three more. Each is matched against every publish.
    /// </summary>
    public const int MaxWebSubscriptions = 64;

    /// <summary>The most member certificates the relay checks for one connection; the next one closes it. A check takes about 0.2 ms.</summary>
    public const int MaxCertificateChecks = 256;

    private const int MaxWebClientIdLength = 64;

    /// <summary>How long the identity check waits for the client's AUTH answer before it gives the connection up.</summary>
    private static readonly TimeSpan IdentityAnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long the relay waits for a CONNECT, and for a client to take a DISCONNECT when its session is taken over. That one
    /// holds the lock every connect needs, so MQTTnet's 100 s would let one dead link shut everybody out.
    /// </summary>
    public static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(10);

    /// <param name="devicePort">The port radios log in on, as it is now; -1 for none.</param>
    /// <param name="approval">Relay Services, when it is registered with this relay (<see cref="RelayServicesOptions"/>). Null: nobody approves anything.</param>
    /// <param name="door">Where Relay Services logs in, and with which key. Null: this relay has none.</param>
    public static void Attach(MqttServer server, PublishRateLimiter limiter, RelayAuthOptions auth, RelayClock clock, Func<int> devicePort, ILogger logger, IBroadcastApproval? approval, ServicesDoor? door)
    {
        if (approval is not null)
            logger.LogInformation("Relay Services is registered (RelayServices): what a web app sends on msh/ passes only with an admin's approval. Radios always pass.");
        else if (door is not null)
            logger.LogWarning("Relay Services can log in, but RelayServices:AsksForApproval is false: nothing is administered, and every web app may broadcast.");
        if (door is { Key: null })
            logger.LogError("RelayServices:PublicKey is not set: Relay Services cannot log in. Relay Services writes its public key to its log when it starts.");

        server.ValidatingConnectionAsync += async e =>
        {
            // The endpoint for Relay Services takes them and nobody else, and no other endpoint takes them.
            if (door is not null && door.IsAt(e))
            {
                if (!await ProvesServicesKeyAsync(e, door.Key, logger))
                {
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }
                if (IsWebClientId(e.ClientId) || await IsHeldByAnotherLoginAsync(server, e.ClientId, ClientKind.Service, ""))
                {
                    RefuseClientId(e, logger);
                    return;
                }
                e.SessionItems[ClientKinds.SessionKey] = ClientKind.Service;
                e.SessionItems[ClientKinds.LoginKey] = "";
                AddServerTime(e, clock);
                return; // like a device: no publish limit to tell, as they never publish
            }

            // Connection rules. A username means a radio, wherever it connected: our web client never sends
            // one, and a radio never sends our auth method. Any auth method on a CONNECT that has a username is ignored,
            // so a login can never turn into a proven web session.
            var hasUser = !string.IsNullOrEmpty(e.UserName);
            if (hasUser || ClientKinds.IsDevicePort(e.ChannelAdapter, devicePort()))
            {
                // Without a configured login nobody can connect this way (fail closed). Never log a password.
                if (!auth.Device.IsConfigured || !hasUser || !Matches(auth.Device, e.UserName, e.RawPassword))
                {
                    logger.LogInformation("Refused device connection {Client} from {Remote}: bad username or password (username '{User}').", ForLog(e.ClientId), e.RemoteEndPoint, ForLog(e.UserName));
                    e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                    return;
                }
                if (IsWebClientId(e.ClientId) || await IsHeldByAnotherLoginAsync(server, e.ClientId, ClientKind.Device, e.UserName))
                {
                    RefuseClientId(e, logger);
                    return;
                }
                // Stored only for a connection that passed its login.
                e.SessionItems[ClientKinds.SessionKey] = ClientKind.Device;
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
            e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.WebChannelsProperty, RelayProtocol.MaxWebChannels));
            // Registered, whether it is up or not: the app then knows before its first send that Broadcast needs an admin.
            if (approval is not null) e.ResponseUserProperties.Add(RelayWire.Property(RelayProtocol.BroadcastApprovalProperty, 1));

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

        // The order of the checks is docs/approvals-contract.md §2.2. The broker works on one packet of a client at a time, so the wait
        // for an answer holds up this client and nobody else. A Will message comes through here as well.
        var forwarded = new ForwardedWebPackets();
        server.InterceptingPublishAsync += async args =>
        {
            var topic = args.ApplicationMessage.Topic;
            var kind = ClientKinds.Get(args.SessionItems);
            var identity = RelayIdentities.Get(args.SessionItems);

            // The kind belongs to the session, the login to this connection. They agree unless a connection came to hold a
            // session another one made (two CONNECTs for one client id crossing): nothing it sends is passed on.
            if (!string.Equals(ClientKinds.LoginOf(args.SessionItems), args.UserName ?? "", StringComparison.Ordinal))
            {
                Refuse(args);
                logger.LogWarning("Client {Client} holds a session made with another login; its publish is dropped and it is disconnected.", args.ClientId);
                Disconnect(server, args.ClientId, MqttDisconnectReasonCode.NotAuthorized, "Not authorized", logger);
                return;
            }

            // First the limit: a publish we refuse costs us as much as one we take.
            var decision = limiter.Check(args.ClientId, kind, TopicAcl.IsWebNamespace(topic));
            if (decision != PublishRateLimiter.Decision.Allowed)
            {
                Refuse(args, MqttPubAckReasonCode.QuotaExceeded); // so the client knows this one did not get through
                if (decision == PublishRateLimiter.Decision.ExceededFirstTime)
                {
                    logger.LogWarning("Client {Client} exceeded its publish rate limit; disconnecting it.", args.ClientId);
                    Disconnect(server, args.ClientId, MqttDisconnectReasonCode.MessageRateTooHigh, "Message rate too high", logger);
                }
                return;
            }

            // A service account never publishes, on either listener, nor through a Will message (MQTTnet dispatches a Will
            // through this interceptor with the session's items). A publishing account would reach radios.
            var held = kind == ClientKind.Web ? WebSubscriptions.Of(args.SessionItems) : null;
            if (!TopicAcl.MayPublish(kind, identity, topic, args.ApplicationMessage.Payload.Length, held))
            {
                Refuse(args);
                logger.LogWarning("Blocked unauthorized publish attempt by {Kind} {Client} on topic: {Topic} ({Length} bytes)", kind, args.ClientId, ForLog(topic), args.ApplicationMessage.Payload.Length);
                return;
            }

            // Where Relay Services is registered it is asked about everything a web app sends on msh/. A radio acts on the envelope and
            // never looks at the topic, so the two have to say the same, or an approval of one would let the other pass. A gateway
            // radio with its MQTT encryption off would send an open packet on with the channel's key.
            MeshEnvelopeHeader? broadcast = null;
            if (approval is not null && kind == ClientKind.Web && !TopicAcl.IsWebNamespace(topic) &&
                !BroadcastEnvelope.TryRead(topic, args.ApplicationMessage.Payload.ToArray(), out broadcast))
            {
                Refuse(args);
                logger.LogWarning("Blocked a publish of {Client} on topic {Topic}: its envelope cannot be read, is open, or names another channel.", args.ClientId, ForLog(topic));
                return;
            }

            // RADIO SAFETY: never keep a retained message. The broker would hand it to every later subscriber, e.g. a
            // radio when it next connects, putting an old packet on the air. Live delivery is unchanged.
            args.ApplicationMessage.Retain = false;
            // RADIO SAFETY: a sender's QoS 1 is between it and us (it learns that we have the packet). Radios subscribe with QoS 1,
            // and nothing may wait for a radio or be handed to it again, so every packet goes on as QoS 0, and as a first copy:
            // receivers drop one that still carries the sender's duplicate flag.
            args.ApplicationMessage.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
            args.ApplicationMessage.Dup = false;

            if (kind == ClientKind.Web)
            {
                // RADIO SAFETY: a packet a web client sends again because our acknowledgment got lost is acknowledged, but not passed on
                // again. It is no new broadcast, so nobody is asked: the radios have it, also when Relay Services is down by now.
                var packet = ForwardedWebPackets.Fingerprint(topic, args.ApplicationMessage.Payload);
                var isRepeat = forwarded.Contains(packet);
                if (!isRepeat)
                {
                    if (broadcast is not null && !await MayBroadcastAsync(approval!, args, identity, broadcast, logger)) return;
                    // Remembered only now, so a refused packet can be sent again. RADIO SAFETY: the client may have reconnected and sent the
                    // same packet again while this copy waited for its answer. Only one of the two gets through here.
                    isRepeat = !forwarded.TryAdd(packet);
                }
                if (isRepeat)
                {
                    args.ProcessPublish = false;
                    logger.LogDebug("Client {Client} sent a packet again that was already passed on.", args.ClientId);
                    return;
                }
            }
            RelayStamp.Apply(args, clock);
        };

        // Nobody may subscribe outside msh/, but for the web/ filters of a proven key, of a Direct channel with its certificate, and of a
        // service account. MQTTnet asks once for each filter and gives every call the same property list, so the list is never edited.
        server.InterceptingSubscriptionAsync += args =>
        {
            var topic = args.TopicFilter?.Topic;
            var kind = ClientKinds.Get(args.SessionItems);
            var held = WebSubscriptions.Of(args.SessionItems);
            var allowed = TopicAcl.MaySubscribe(kind, RelayIdentities.Get(args.SessionItems), topic, held, args.UserProperties);
            args.UserProperties = null; // MQTTnet would send the client's own properties, its certificates, back in the SUBACK
            if (allowed && (kind != ClientKind.Web || held.TryHold(topic!))) return Task.CompletedTask;

            logger.LogWarning("Blocked a subscription of {Client} ({Why}): {Topic}", args.ClientId, allowed ? "too many" : "not authorized", ForLog(topic));
            args.ProcessSubscription = false;
            args.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized; // else the SUBACK says "granted", and the app writes to a channel once it has that
            args.CloseConnection = true;
            return Task.CompletedTask;
        };
        server.InterceptingUnsubscriptionAsync += args =>
        {
            if (ClientKinds.Get(args.SessionItems) == ClientKind.Web) WebSubscriptions.Of(args.SessionItems).Release(args.Topic);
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

    /// <summary>The publish goes nowhere, and its sender is told so: a refused publish is never acknowledged as accepted.</summary>
    private static void Refuse(InterceptingPublishEventArgs args, MqttPubAckReasonCode reason = MqttPubAckReasonCode.NotAuthorized)
    {
        args.ProcessPublish = false;
        args.Response.ReasonCode = reason;
    }

    /// <summary>
    /// Asks Relay Services about one packet of a web app, and refuses it on anything but a yes. A sealed message is asked about under the
    /// key its session proved, so it must name that key's node as its sender; a packet on a channel's topic by its channel alone, also
    /// when it goes to one node. Only a refusal that comes from the approval says why (<see cref="RelayProtocol.BroadcastRefusalProperty"/>):
    /// with it the app sends the text on <c>web/</c> instead.
    /// </summary>
    private static async Task<bool> MayBroadcastAsync(IBroadcastApproval approval, InterceptingPublishEventArgs args, RelayIdentity? identity, MeshEnvelopeHeader packet, ILogger logger)
    {
        var channel = packet.Conversation.ChannelName;
        BroadcastVerdict verdict;
        if (channel is not null) verdict = await approval.ForChannelAsync(channel, packet.Conversation.ChannelHash, args.CancellationToken);
        else if (identity is { Proven: true } && packet.From == identity.Node) verdict = await approval.ForMessageAsync(identity.PublicKey, packet.To, args.CancellationToken);
        else
        {
            Refuse(args);
            logger.LogWarning("Blocked a sealed message of {Client}: its sender is not the node of a key the session proved.", args.ClientId);
            return false;
        }
        if (verdict == BroadcastVerdict.Allowed) return true;

        Refuse(args);
        var notApproved = verdict == BroadcastVerdict.NotApproved;
        args.Response.UserProperties = [RelayWire.Property(RelayProtocol.BroadcastRefusalProperty, notApproved ? RelayProtocol.BroadcastNotApproved : RelayProtocol.BroadcastUnchecked)];
        // Without an answer whoever asked has logged it, once for many packets.
        logger.Log(notApproved ? LogLevel.Information : LogLevel.Debug, "Refused a broadcast of {Client} on {Channel}: {Why}.", args.ClientId,
            ForLog(channel ?? MeshTopic.PkiChannel), notApproved ? "not approved" : "Relay Services gave no answer");
        return false;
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

        return new RelayIdentity(publicKey, node, await ProvesAsync(e, publicKey, RelayIdentityProof.LoginTo.Relay, logger));
    }

    /// <summary>
    /// Whether the connection proves the key of Relay Services. The key it says is its own is logged when it is another: that is the one to put
    /// into the settings, when the operator knows it.
    /// </summary>
    private static async Task<bool> ProvesServicesKeyAsync(ValidatingConnectionEventArgs e, byte[]? key, ILogger logger)
    {
        if (!string.IsNullOrEmpty(e.UserName) || e.AuthenticationMethod != RelayProtocol.ServiceAuthMethod || !RelayIdentityProof.TryParseHello(e.AuthenticationData ?? [], out var shown))
        {
            logger.LogWarning("Refused {Client} from {Remote} on the endpoint for Relay Services: it does not log in as they do.", ForLog(e.ClientId), e.RemoteEndPoint);
            return false;
        }
        if (key is null || !shown.AsSpan().SequenceEqual(key))
        {
            logger.LogWarning("Refused {Client} from {Remote} on the endpoint for Relay Services: its public key {Key} is not RelayServices:PublicKey.", ForLog(e.ClientId), e.RemoteEndPoint, Convert.ToBase64String(shown));
            return false;
        }
        if (await ProvesAsync(e, key, RelayIdentityProof.LoginTo.RelayAsServices, logger)) return true;
        logger.LogWarning("Refused {Client} from {Remote} on the endpoint for Relay Services: it does not hold the private key.", ForLog(e.ClientId), e.RemoteEndPoint);
        return false;
    }

    /// <summary>Challenges the client to prove the private half of <paramref name="publicKey"/>. Throws when it has gone away or does not answer in time.</summary>
    private static async Task<bool> ProvesAsync(ValidatingConnectionEventArgs e, byte[] publicKey, RelayIdentityProof.LoginTo login, ILogger logger)
    {
        var (oneTimePrivateKey, challenge) = RelayIdentityProof.CreateChallenge();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(e.CancellationToken);
        timeout.CancelAfter(IdentityAnswerTimeout);
        try
        {
            var result = await e.ExchangeEnhancedAuthenticationAsync(new ExchangeEnhancedAuthenticationOptions { AuthenticationData = challenge }, timeout.Token);
            return result.AuthenticationData is { } answer && RelayIdentityProof.Verify(login, oneTimePrivateKey, publicKey, challenge, e.ClientId, answer);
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
            return false;
        }
        finally { Array.Clear(oneTimePrivateKey); }
    }

    private static bool Matches(RelayDeviceAuthOptions expected, string? userName, byte[]? rawPassword)
    {
        var user = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Username!), Encoding.UTF8.GetBytes(userName ?? ""));
        var pass = FixedTimeEquals(Encoding.UTF8.GetBytes(expected.Password!), rawPassword ?? []);
        return user & pass; // no short-circuit
    }

    private static bool FixedTimeEquals(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
}
