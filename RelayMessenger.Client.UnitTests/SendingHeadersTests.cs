using Meshtastic.Protobufs;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>
/// What the web app puts on a publish (docs/no-server-keys-plan.md §2.4): the app headers that tell Relay Services a text was
/// sent, which of them each kind of packet carries, and that nothing private is ever part of what is sent.
/// </summary>
public class SendingHeadersTests
{
    private const string Open = "Open";
    private static readonly string PrivatePsk = PushClientTests.PrivatePsk;
    private static readonly MeshChannel PrivateChannel = MeshChannel.FromBase64("Private", PrivatePsk);
    private static readonly MeshChannel DefaultChannel = MeshChannel.FromBase64("LongFast", "AQ==");
    private static readonly DirectChannelKey PrivateKey = DirectChannelKeys.Derive(PrivateChannel.Name, PrivateChannel.Key);

    private readonly FakeRelay _relay = new();

    private async Task<(DirectPeer A, MeshIdentity Radio)> StartAsync()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        await a.Channels.SaveAsync([new ChannelConfig("LongFast", "AQ==", BroadcastPosition: true).OnAir(0), new ChannelConfig("Private", PrivatePsk).OnAir(1), new ChannelConfig(Open, "").OnAir(2)]);
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Radio", "RAD", radio.PublicKey, "X", DateTime.UtcNow), channel: "LongFast");
        return (a, radio);
    }

    private static (string Topic, DecodedMeshPacket Packet, IReadOnlyDictionary<string, string> Headers)[] Sent(DirectPeer a, MeshIdentity radio)
    {
        (string, byte[], IReadOnlyDictionary<string, string>)[] sent;
        lock (a.MeshSent) sent = a.MeshSent.ToArray();
        return sent.Select(p => (p.Item1, MeshPacketCodec.TryDecode(p.Item2, [DefaultChannel, PrivateChannel, new MeshChannel(Open, [])], a.Me, _ => radio.PublicKey)!, p.Item3)).ToArray();
    }

    private static bool IsText(DecodedMeshPacket p) => p.Data is { Portnum: PortNum.TextMessageApp, Emoji: 0 };

    private static string Hex(byte[] key) => Convert.ToHexStringLower(key);

    // ---- A channel's texts ----

    [Fact]
    public async Task AChannelText_CarriesKindKeyAndSignature()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendTextAsync("hello", "Private");

        var (topic, packet, headers) = Sent(a, radio).Single(p => IsText(p.Packet));
        Assert.Contains("/Private/", topic);
        Assert.Equal(3, headers.Count);
        Assert.Equal(AppHeaders.KindText, headers[AppHeaders.Kind]);
        Assert.Equal(PrivateKey.ChannelId, headers[AppHeaders.Channel]);
        // The signature binds this text's sender, packet id and channel: it is what a server verifies, with the public key alone.
        Assert.True(ChannelSignature.VerifyText(PrivateKey.PublicKey, a.Me.PublicKey, packet.Packet.Id, "Private", Convert.FromBase64String(headers[AppHeaders.Signature])));
        Assert.False(ChannelSignature.VerifyText(PrivateKey.PublicKey, a.Me.PublicKey, packet.Packet.Id + 1, "Private", Convert.FromBase64String(headers[AppHeaders.Signature])));
        Assert.False(ChannelSignature.VerifyText(PrivateKey.PublicKey, a.Me.PublicKey, packet.Packet.Id, "Other", Convert.FromBase64String(headers[AppHeaders.Signature])));
    }

    [Fact]
    public async Task AChannelReply_CarriesThem()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendTextAsync("an answer", "Private", replyId: 4242);

        var (_, packet, headers) = Sent(a, radio).Single(p => IsText(p.Packet));
        Assert.Equal(4242u, packet.Data!.ReplyId);
        Assert.Equal([AppHeaders.Channel, AppHeaders.Kind, AppHeaders.Signature], headers.Keys.Order());
        Assert.True(ChannelSignature.VerifyText(PrivateKey.PublicKey, a.Me.PublicKey, packet.Packet.Id, "Private", Convert.FromBase64String(headers[AppHeaders.Signature])));
    }

    [Fact]
    public async Task AKeylessChannelsText_CarriesThemAsAnyOther()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendTextAsync("anyone?", Open);

        var (topic, packet, headers) = Sent(a, radio).Single(p => IsText(p.Packet));
        Assert.Contains("/Open/", topic);
        var key = DirectChannelKeys.Derive(Open, []); // made from the name alone
        Assert.Equal(key.ChannelId, headers[AppHeaders.Channel]);
        Assert.True(ChannelSignature.VerifyText(key.PublicKey, a.Me.PublicKey, packet.Packet.Id, Open, Convert.FromBase64String(headers[AppHeaders.Signature])));
    }

    [Fact]
    public async Task AChannelsOtherPackets_CarryNoHeader()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendTextAsync("hello", "Private");
        var text = a.Router.Messages.Single(m => m.IsOutgoing && m.Text == "hello");
        await a.Router.SendReactionAsync(text, "👍");
        await a.Router.SendPositionAsync(47.0, 8.0);
        await a.Router.RequestPositionAsync(radio.NodeNum);

        var channelPackets = Sent(a, radio).Where(p => !p.Topic.Contains("/PKI/")).ToArray();
        Assert.Contains(channelPackets, p => p.Packet.Data?.Portnum == PortNum.NodeinfoApp);
        Assert.Contains(channelPackets, p => p.Packet.Data is { Emoji: 1 }); // the reaction
        Assert.Contains(channelPackets, p => p.Packet.Data?.Portnum == PortNum.PositionApp);
        Assert.All(channelPackets.Where(p => !IsText(p.Packet)), p => Assert.Empty(p.Headers)); // only the text says anything
        Assert.Single(channelPackets, p => p.Headers.Count > 0);
    }

    // ---- A DM over the mesh ----

    [Fact]
    public async Task APkiText_CarriesKindAndTheRecipientsPublicKey()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendDirectTextAsync(radio.NodeNum, "psst");

        var (topic, _, headers) = Sent(a, radio).Single(p => p.Topic.Contains("/PKI/"));
        Assert.Contains("/PKI/", topic);
        Assert.Equal(new SortedDictionary<string, string> { [AppHeaders.Kind] = AppHeaders.KindText, [AppHeaders.To] = Hex(radio.PublicKey) }, new SortedDictionary<string, string>(headers.ToDictionary(h => h.Key, h => h.Value)));
    }

    [Fact]
    public async Task EveryPkiPacket_CarriesAppTo()
    {
        var (a, radio) = await StartAsync();
        await a.Router.SendDirectTextAsync(radio.NodeNum, "psst");
        var dm = a.Router.Messages.Single(m => m.IsOutgoing && m.Text == "psst");
        await a.Router.SendReactionAsync(dm, "👍");
        await a.Router.SendLocationAsync(radio.NodeNum, new GeoPosition(47.0, 8.0, null), precise: true);
        // A radio's text asks us for an acknowledgment: our answer is a PKI packet too.
        var ask = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("ping"), wantAck: true);
        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(ask.Topic, ask.Payload, null, false));
        await DirectPeer.UntilAsync(() => Sent(a, radio).Any(p => p.Packet.Data?.Portnum == PortNum.RoutingApp));

        var pki = Sent(a, radio).Where(p => p.Topic.Contains("/PKI/")).ToArray();
        Assert.Contains(pki, p => IsText(p.Packet));                                      // the text
        Assert.Contains(pki, p => p.Packet.Data is { Emoji: 1 });                         // a reaction
        Assert.Contains(pki, p => p.Packet.Data?.Portnum == PortNum.PositionApp);         // a shared position
        Assert.Contains(pki, p => p.Packet.Data?.Portnum == PortNum.RoutingApp);          // an acknowledgment
        Assert.All(pki, p => Assert.Equal(Hex(radio.PublicKey), p.Headers[AppHeaders.To]));
        // Only a text says it is one: a reaction, a position and an acknowledgment must never alert.
        Assert.All(pki, p => Assert.Equal(IsText(p.Packet), p.Headers.ContainsKey(AppHeaders.Kind)));
        Assert.All(pki, p => Assert.DoesNotContain(p.Headers.Keys, k => k is AppHeaders.Channel or AppHeaders.Signature));
    }

    // ---- Sent again ----

    /// <summary>A text the relay did not confirm; then the relay answers again.</summary>
    private static async Task<(ChatMessage Failed, DirectPeer A)> UnconfirmedAsync(DirectPeer a, MeshIdentity radio, bool direct, string? channel = null)
    {
        var tries = 0;
        a.Mqtt.Setup(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .Returns((string topic, byte[] payload, IReadOnlyDictionary<string, string> headers, CancellationToken _) =>
            {
                lock (a.MeshSent) a.MeshSent.Add((topic, payload, headers));
                // Only the text is left unconfirmed (our names may go ahead of it on a channel).
                var text = IsText(MeshPacketCodec.TryDecode(payload, [DefaultChannel, PrivateChannel], a.Me, _ => radio.PublicKey)!);
                return !text || Interlocked.Increment(ref tries) > 1 ? Task.CompletedTask : Task.FromException(new PublishUnconfirmedException("silence"));
            });
        if (direct) await a.Router.SendDirectTextAsync(radio.NodeNum, "hello"); else await a.Router.SendTextAsync("hello", channel);
        var failed = a.Router.Messages.Single(m => m.IsOutgoing && m.Text == "hello");
        await DirectPeer.UntilAsync(() => a.Router.IsFailed(failed));
        return (failed, a);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResentText_CarriesTheSameHeaders(bool direct)
    {
        var (a, radio) = await StartAsync();
        var (failed, _) = await UnconfirmedAsync(a, radio, direct, "Private");
        Assert.True(await a.Router.ResendAsync(failed));
        await DirectPeer.UntilAsync(() => !a.Router.IsQueued(failed));

        var texts = Sent(a, radio).Where(p => IsText(p.Packet)).ToArray();
        Assert.Equal(2, texts.Length); // the app's send and the user's
        Assert.All(texts, t => Assert.Equal(texts[0].Packet.Packet.Id, t.Packet.Packet.Id)); // the same packet: an app or a radio that has it drops it
        Assert.All(texts, t => Assert.Equal(texts[0].Headers.OrderBy(h => h.Key), t.Headers.OrderBy(h => h.Key)));
        Assert.NotEmpty(texts[^1].Headers);
        if (direct) Assert.Equal(Hex(radio.PublicKey), texts[^1].Headers[AppHeaders.To]);
        else Assert.True(ChannelSignature.VerifyText(PrivateKey.PublicKey, a.Me.PublicKey, texts[^1].Packet.Packet.Id, "Private", Convert.FromBase64String(texts[^1].Headers[AppHeaders.Signature])));
    }

    // ---- Direct on web/ ----

    [Fact]
    public async Task ADirectMessageOnWeb_CarriesNoHeader()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann");
        var b = await DirectPeer.StartAsync(_relay, "Bob");
        a.Know(b); b.Know(a);
        a.OpenThread(b); b.OpenThread(a);

        await a.Router.SendDirectTextAsync(b.Me.NodeNum, "hi Bob");
        var dm = a.Router.Messages.Single(m => m.IsOutgoing && m.Text == "hi Bob");
        await a.Router.SendReactionAsync(dm, "👍");
        await DirectPeer.UntilAsync(() => a.WebPublished.Count >= 2);

        // web/ has no place for a header at all (its topic names both keys and the kind), and nothing of it goes through the msh/ publish.
        a.Mqtt.Verify(m => m.PublishAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(a.MeshSent);
    }

    // ---- Nothing private ----

    [Fact]
    public async Task NothingSent_CarriesAPrivateKeyOrPsk()
    {
        var (a, radio) = await StartAsync();
        var secrets = new List<byte[]> { a.Me.PrivateKey };
        foreach (var (name, psk) in new[] { ("Private", PrivatePsk), ("LongFast", "AQ=="), (Open, "") })
        {
            var expanded = MeshCrypto.ExpandPsk(psk);
            var direct = DirectChannelKeys.Derive(name, expanded);
            secrets.AddRange([direct.Secret, direct.PrivateKey, direct.SealingKey]); // of a channel without a key too: its secret is made from the name alone
            if (expanded.Length == 0) continue;
            secrets.Add(expanded);
            secrets.Add(ChannelSigner.Derive(expanded)!.PrivateKey);
        }

        // What goes to the relay: a text, a reply, a DM, a reaction, a share, a position, the NodeInfo, an acknowledgment, a resend,
        // and Direct a text and a reaction.
        await a.Router.SendTextAsync("hello", "Private");
        await a.Router.SendTextAsync("hello all", "LongFast", replyId: 7);
        await a.Router.SendDirectTextAsync(radio.NodeNum, "psst");
        await a.Router.SendReactionAsync(a.Router.Messages.Single(m => m.Text == "hello"), "👍");
        await a.Router.SendLocationAsync(radio.NodeNum, new GeoPosition(47.0, 8.0, null), precise: true);
        await a.Router.SendPositionAsync(47.0, 8.0);
        var ask = MeshPacketCodec.BuildPkiPacket("US", radio, a.Me.NodeNum, a.Me.PublicKey, MeshPacketCodec.TextData("ping"), wantAck: true);
        a.Mqtt.Raise(m => m.RawMessageReceived += null, new MeshDelivery(ask.Topic, ask.Payload, null, false));
        await DirectPeer.UntilAsync(() => Sent(a, radio).Any(p => p.Packet.Data?.Portnum == PortNum.RoutingApp));

        foreach (var name in new[] { "Private", "LongFast", Open })
        {
            await a.Channels.SetModeAsync(name, RelayMessenger.Client.Services.Direct.DeliveryMode.Direct);
            await a.Router.SendTextAsync("quietly in " + name, name);
            await a.Router.SendReactionAsync(a.Router.Messages.Single(m => m.Text == "quietly in " + name), "👍");
        }
        // A link that gives history: the channel hears that there is one, and nothing of what makes it good.
        await a.Router.TellOfLinkAsync("Private", 4711);
        var stamp = HistoryStamp.Of(true, 5_000, Enumerable.Repeat((byte)0xC7, HistoryStamp.MacLength).ToArray());
        await a.Channels.JoinAsync([a.Channels.Find("Private")! with { LinkStamps = stamp.Text }]);
        byte[][] onTheWire = [.. secrets, stamp.Mac()];
        await DirectPeer.UntilAsync(() => a.WebPublished.Count == 7);

        var captured = new List<(string What, byte[] Bytes)>();
        foreach (var (topic, payload) in a.WebPublished) captured.AddRange([(topic, System.Text.Encoding.UTF8.GetBytes(topic)), ("payload of " + topic, payload)]);
        // What a SUBSCRIBE shows for each channel.
        var ring = new ChannelKeyring();
        captured.AddRange(a.Channels.Channels.Select(c => ("proof of " + c.Name, System.Text.Encoding.UTF8.GetBytes(ring.DirectProofOf(c.Name, c.Key, a.Me.PublicKey)))));
        lock (a.MeshSent)
            foreach (var (topic, payload, headers) in a.MeshSent)
            {
                captured.Add((topic, System.Text.Encoding.UTF8.GetBytes(topic)));
                captured.Add(("payload of " + topic, payload));
                foreach (var (name, value) in headers) captured.Add(($"header {name}", System.Text.Encoding.UTF8.GetBytes(name + "\n" + value)));
            }
        Assert.True(captured.Count > 8);
        SecretsNotIn(onTheWire, captured); // the stamp of the link we joined with is shown to Relay Services, and to nobody on the relay

        // What goes to Relay Services: the registration, requests of every kind, an admin's pre-approval, the statuses, a cursor
        // and the hub's watch.
        var services = new FakeRelayServices { Access = ServicesAccess.Admin };
        services.Handle = (_, route, body) => route switch
        {
            ServicesRoutes.PushSubscribe => (200, new PushStatesResponse([], []), null),
            ServicesRoutes.ApprovalRequests => (200, new ApprovalStatus(((ApprovalRequestBody)body!).Conversations[0].Id, ApprovalStates.Approved), null),
            ServicesRoutes.ApprovalStatus => (200, new ApprovalStatusResponse([]), null),
            _ => (200, null, null),
        };
        var ids = new ConversationIds(a.Channels, a.Identity, a.Nodes, new ChannelKeyring());
        var push = new PushClient(services, ids);
        var configs = a.Channels.Configs;
        await push.SubscribeAsync(new PushSubscriptionInfo("https://push.example/e", "p", "a"), configs, allDirects: true, [Hex(radio.PublicKey)]);
        var approvals = new ApprovalsClient(services, a.Identity, a.Channels, ids, new Mock<IStorageInterop>().Object);
        await approvals.AskAsync(ApprovalKinds.Broadcast, ConversationKey.ForChannel("Private"), number: 1);
        await approvals.AskAsync(ApprovalKinds.History, ConversationKey.ForChannel(Open));
        await approvals.AskAsync(ApprovalKinds.Broadcast, ConversationKey.ForDirect(radio.NodeNum));
        await approvals.PreApproveAsync("Private", PrivatePsk, ApprovalKinds.All.ToArray(), 2);
        await approvals.RefreshAsync();
        await approvals.IdleAsync();
        using (var sync = new HistorySync(a.Mqtt.Object, services, (_, _, _, _) => Task.CompletedTask, a.Channels, a.Conversations, a.Identity, ids, new Mock<IStorageInterop>().Object, approvals))
        {
            a.Mqtt.Raise(m => m.OnConnectionStatusChanged += null, true);
            await DirectPeer.UntilAsync(() => services.To(ServicesRoutes.HistorySync).Count > 0);
        }
        Assert.Contains(services.To(ServicesRoutes.HistorySync), c => ((HistorySyncRequest)c.Body!).Stamps!.Any(shown => shown.Stamp == stamp.Text));
        await services.SendAsync(HttpMethod.Post, ServicesRoutes.HistoryCursors, new HistoryCursorsRequest([new HistoryCursor(TestIds.Dm(1, 2), 1_000)]));
        lock (services.Calls)
            foreach (var (method, route, body) in services.Calls)
                captured.Add(($"{method} {route}", System.Text.Encoding.UTF8.GetBytes(route + "\n" + (body is null ? "" : System.Text.Encoding.UTF8.GetString(ServicesJson.Serialize(body))))));
        captured.Add(("watch", System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(ServicesJson.Serialize(services.Watched.ToArray())))));
        Assert.Contains(captured, c => c.What == "POST " + ServicesRoutes.HistoryCursors);
        Assert.True(captured.Count(c => c.What.StartsWith("POST ")) >= 5);

        SecretsNotIn(secrets, captured);
    }

    /// <summary>
    /// Each secret, raw, as base64 (standard and URL-safe) and as hex (either case), must be nowhere in what was captured. The check is
    /// proved able to fail first: a capture that does hold a secret is found in every one of those forms.
    /// </summary>
    internal static void SecretsNotIn(IReadOnlyList<byte[]> secrets, IReadOnlyList<(string What, byte[] Bytes)> captured)
    {
        foreach (var secret in secrets)
        {
            foreach (var form in Forms(secret))
            {
                foreach (var planted in new[] { form, [1, 2, 3, .. form, 4] })
                    Assert.True(Contains(planted, form), "the search finds a secret in the form " + System.Text.Encoding.UTF8.GetString(form.Take(8).ToArray()));
                foreach (var (what, bytes) in captured)
                    Assert.False(Contains(bytes, form), $"{what} holds a secret ({System.Text.Encoding.UTF8.GetString(form.Take(8).ToArray())}…)");
            }
        }
    }

    private static IEnumerable<byte[]> Forms(byte[] secret)
    {
        yield return secret;
        var b64 = Convert.ToBase64String(secret);
        foreach (var text in new[] { b64, b64.TrimEnd('='), b64.Replace('+', '-').Replace('/', '_').TrimEnd('='), Convert.ToHexStringLower(secret), Convert.ToHexString(secret) })
            yield return System.Text.Encoding.UTF8.GetBytes(text);
    }

    private static bool Contains(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) => needle.Length > 0 && haystack.IndexOf(needle) >= 0;
}
