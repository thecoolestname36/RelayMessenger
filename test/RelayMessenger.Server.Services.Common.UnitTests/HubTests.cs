using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;
using MembershipCache = RelayMessenger.Server.Services.Common.Membership.Membership;

namespace RelayMessenger.Server.Services.Common.UnitTests;

public class HubTests
{
    /// <summary>A hub with a fake connection: records group adds and removes, and whether it was aborted.</summary>
    private sealed class Harness
    {
        public FakeTrust Trust { get; } = new();
        public HubConnectionLimiter Limiter { get; } = new();
        public List<string> Groups { get; } = [];
        public bool Aborted { get; private set; }
        public RelayServicesHub Hub { get; }
        public TestIdentity Who { get; }

        public Harness(TestIdentity? who = null, HubConnectionLimiter? limiter = null, FakeTrust? trust = null)
        {
            Who = who ?? new TestIdentity();
            Limiter = limiter ?? Limiter;
            Trust = trust ?? Trust;
            Hub = new RelayServicesHub(Trust, Limiter, new MembershipCache());

            var groups = new Mock<IGroupManager>();
            groups.Setup(g => g.AddToGroupAsync("c1", It.IsAny<string>(), default)).Returns<string, string, CancellationToken>((_, g, _) => { Groups.Add(g); return Task.CompletedTask; });
            groups.Setup(g => g.RemoveFromGroupAsync("c1", It.IsAny<string>(), default)).Returns<string, string, CancellationToken>((_, g, _) => { Groups.Remove(g); return Task.CompletedTask; });
            var context = new Mock<HubCallerContext>();
            context.SetupGet(c => c.ConnectionId).Returns("c1");
            context.SetupGet(c => c.Items).Returns(new Dictionary<object, object?>());
            context.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
            context.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ServicesAuth.KeyClaim, Who.Key), new Claim(ServicesAuth.NodeClaim, Who.Node.ToString())], "test")));
            context.Setup(c => c.Abort()).Callback(() => Aborted = true);
            Hub.Context = context.Object;
            Hub.Groups = groups.Object;
        }
    }

    [Fact]
    public async Task OnConnect_JoinsTheKeysGroup_AndAnAdminAlsoTheAdminsGroup()
    {
        var user = new Harness();
        await user.Hub.OnConnectedAsync();
        Assert.Equal([ServicesHub.KeyGroup(user.Who.Key)], user.Groups);

        var admin = new Harness();
        admin.Trust.Levels[admin.Who.Key] = TrustLevel.Admin;
        await admin.Hub.OnConnectedAsync();
        Assert.Equal([ServicesHub.KeyGroup(admin.Who.Key), ServicesHub.AdminsGroup], admin.Groups);
    }

    [Fact]
    public async Task Watch_ReplacesTheConversationGroups_AndSkipsJunkAndSomeoneElsesDm()
    {
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var hiking = new TestChannel("Hiking");
        var camping = new TestChannel("Camping");
        var peer = new TestIdentity();
        var mine = KeyedConversationId.Direct(h.Who.PublicKey, peer.PublicKey).ToString();
        var theirs = KeyedConversationId.Direct(new TestIdentity().PublicKey, peer.PublicKey).ToString();

        await h.Hub.Watch([hiking.Proof(h.Who), new(mine), new(theirs), new("junk"), new(""), null!]);
        Assert.Equal([ServicesHub.KeyGroup(h.Who.Key), ServicesHub.ConversationGroup(hiking.Id.ToString()), ServicesHub.ConversationGroup(mine)], h.Groups);

        await h.Hub.Watch([camping.Proof(h.Who), hiking.Proof(h.Who)]); // replaces: mine is gone, camping added
        Assert.Equal(
            new[] { ServicesHub.KeyGroup(h.Who.Key), ServicesHub.ConversationGroup(hiking.Id.ToString()), ServicesHub.ConversationGroup(camping.Id.ToString()) }.Order(),
            h.Groups.Order());

        await h.Hub.Watch([]);
        Assert.Equal([ServicesHub.KeyGroup(h.Who.Key)], h.Groups);
    }

    [Fact]
    public async Task Watch_SkipsAConversationTheCallerIsNotAMemberOf()
    {
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var hiking = new TestChannel("Hiking");
        var camping = new TestChannel("Camping");
        var other = new TestIdentity();
        var keyless = KeyedConversationId.Channel("Open", 0x42, ChannelKeyId.Keyless).ToString();
        var open = RelayMessenger.Client.Services.Mesh.ChannelSigner.ConversationId("Open", []).ToString();

        await h.Hub.Watch([
            new(hiking.Id.ToString()),                              // no certificate
            new(hiking.Id.ToString(), hiking.Certificate(other)),   // someone else's certificate
            new(camping.Id.ToString(), hiking.Certificate(h.Who)),  // another channel's certificate
            new(keyless, hiking.Certificate(h.Who)),                // no key, but a hash that is not the name's
            new(hiking.DirectId.ToString(), hiking.Certificate(h.Who)), // the certificate of the channel's other side
            new(camping.DirectId.ToString(), hiking.DirectCertificate(h.Who)),
            camping.Proof(h.Who),                                   // the member entries
            hiking.DirectProof(h.Who),
            new(open),                                              // no key: anybody
        ]);
        Assert.Equal([ServicesHub.KeyGroup(h.Who.Key), ServicesHub.ConversationGroup(camping.Id.ToString()),
            ServicesHub.ConversationGroup(hiking.DirectId.ToString()), ServicesHub.ConversationGroup(open)], h.Groups);
    }

    [Fact]
    public async Task Watch_TakesAtMostTheConversationCap()
    {
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var many = Enumerable.Range(0, ServicesLimits.MaxConversations + 50).Select(i => new TestChannel("Chan" + i).Proof(h.Who)).ToArray();
        await h.Hub.Watch(many);
        Assert.Equal(ServicesLimits.MaxConversations, h.Groups.Count(g => g.StartsWith("conv:")));
    }

    [Fact]
    public async Task Watch_TakesTwoHundredConversationsWithProofs()
    {
        // The widest legal call: 200 channels with long names, each with its certificate, must fit the hub's limit.
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var proofs = Enumerable.Range(0, ServicesLimits.MaxConversations)
            .Select(i => new TestChannel((i.ToString("D3") + new string('x', 25))).Proof(h.Who)).ToArray();
        var wire = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(proofs, ServicesJson.Options);
        Assert.True(wire.Length < ServicesLimits.MaxBodyBytes, $"{wire.Length} bytes");

        await using var app = await TestApp.StartAsync();
        Assert.Equal(ServicesLimits.MaxBodyBytes, app.Services.GetRequiredService<IOptions<HubOptions>>().Value.MaximumReceiveMessageSize);

        await h.Hub.Watch(proofs);
        Assert.Equal(ServicesLimits.MaxConversations, h.Groups.Count(g => g.StartsWith("conv:")));
    }

    [Fact]
    public async Task AKeyIsCappedAtTheConnectionLimit_AndALeavingConnectionFreesASlot()
    {
        var limiter = new HubConnectionLimiter();
        var who = new TestIdentity();
        var open = new List<Harness>();
        for (var i = 0; i < ServicesLimits.MaxHubConnectionsPerKey; i++)
        {
            var h = new Harness(who, limiter);
            await h.Hub.OnConnectedAsync();
            Assert.False(h.Aborted);
            open.Add(h);
        }
        var over = new Harness(who, limiter);
        await over.Hub.OnConnectedAsync();
        Assert.True(over.Aborted);
        Assert.Empty(over.Groups);
        await over.Hub.OnDisconnectedAsync(null); // the aborted one never counted
        Assert.Equal(ServicesLimits.MaxHubConnectionsPerKey, limiter.Count(who.Key));

        await open[0].Hub.OnDisconnectedAsync(null);
        var again = new Harness(who, limiter);
        await again.Hub.OnConnectedAsync();
        Assert.False(again.Aborted);

        var other = new Harness(new TestIdentity(), limiter); // another key is not affected
        await other.Hub.OnConnectedAsync();
        Assert.False(other.Aborted);
    }

    [Fact]
    public async Task AConnectThatFails_GivesItsSlotBack()
    {
        // SignalR calls no OnDisconnectedAsync for a connection whose OnConnectedAsync threw.
        var trust = new Mock<ITrustedUsers>();
        trust.Setup(t => t.GetTrustAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));
        var h = new Harness();
        var failing = new RelayServicesHub(trust.Object, h.Limiter, new MembershipCache()) { Context = h.Hub.Context, Groups = h.Hub.Groups };

        await Assert.ThrowsAsync<InvalidOperationException>(failing.OnConnectedAsync);

        Assert.Equal(0, h.Limiter.Count(h.Who.Key));
    }

    [Fact]
    public void TheLimiter_CountsDownToNothing()
    {
        var limiter = new HubConnectionLimiter { Max = 2 };
        Assert.True(limiter.TryEnter("k"));
        Assert.True(limiter.TryEnter("k"));
        Assert.False(limiter.TryEnter("k"));
        Assert.Equal(2, limiter.Count("k"));
        limiter.Leave("k");
        limiter.Leave("k");
        Assert.Equal(0, limiter.Count("k"));
        Assert.True(limiter.TryEnter("k"));
    }

    [Fact]
    public async Task TheNotifier_SendsNudgesToTheRightGroups()
    {
        var sent = new List<(string Group, string Method, object?[] Args)>();
        var hub = new Mock<IHubContext<RelayServicesHub>>();
        var clients = new Mock<IHubClients>();
        IClientProxy ProxyOf(string groups)
        {
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Returns<string, object?[], CancellationToken>((m, a, _) => { sent.Add((groups, m, a)); return Task.CompletedTask; });
            return proxy.Object;
        }
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns<string>(ProxyOf);
        clients.Setup(c => c.Groups(It.IsAny<IReadOnlyList<string>>())).Returns<IReadOnlyList<string>>(groups => ProxyOf(string.Join(" + ", groups)));
        hub.SetupGet(h => h.Clients).Returns(clients.Object);
        IHubNotifier notifier = new HubNotifier(hub.Object);

        var conversation = new TestChannel("Hiking").Id;
        var news = new ApprovalNews(ApprovalKinds.Broadcast, conversation.ToString(), ApprovalStates.Approved, 3);
        await notifier.ApprovalChangedAsync(news, "KEY");
        await notifier.ApprovalChangedAsync(news);
        await notifier.AdminChangedAsync(3);
        await notifier.StatusChangedAsync(conversation);

        Assert.Equal(
            [
                // One message to both groups: who asked and watches as well gets it once.
                (ServicesHub.ConversationGroup(conversation.ToString()) + " + " + ServicesHub.KeyGroup("KEY"), ServicesHub.ApprovalChanged, 1),
                (ServicesHub.ConversationGroup(conversation.ToString()), ServicesHub.ApprovalChanged, 1),
                (ServicesHub.AdminsGroup, ServicesHub.AdminChanged, 1),
                (ServicesHub.ConversationGroup(conversation.ToString()), ServicesHub.StatusChanged, 1),
            ],
            sent.Select(s => (s.Group, s.Method, s.Args.Length)));
        Assert.Equal(news, sent[0].Args[0]);
        Assert.Equal(news, sent[1].Args[0]);
        Assert.Equal(3, sent[2].Args[0]);
        Assert.Equal(conversation.ToString(), sent[3].Args[0]);
    }

    /// <summary>The hub only nudges: its one client-callable method takes ids, the notifier sends no bytes, no packet type exists in Common.</summary>
    [Fact]
    public void Hub_NeverCarriesPackets()
    {
        var hubMethods = typeof(RelayServicesHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType == typeof(Task) && m.Name is not ("OnConnectedAsync" or "OnDisconnectedAsync")).ToList();
        var watch = Assert.Single(hubMethods);
        Assert.Equal(ServicesHub.Watch, watch.Name);
        Assert.Equal([typeof(ConversationProof[])], watch.GetParameters().Select(p => p.ParameterType));

        foreach (var method in typeof(IHubNotifier).GetMethods())
            Assert.All(method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)),
                p => Assert.Contains(p.ParameterType, new[] { typeof(string), typeof(int), typeof(KeyedConversationId), typeof(ApprovalNews) }));
        // The news of an approval is what, of which conversation, how far, and the channel's number.
        Assert.All(typeof(ApprovalNews).GetProperties(), p => Assert.Contains(p.PropertyType, new[] { typeof(string), typeof(int?) }));

        // Nothing in Common's hub namespace refers to a packet or history type.
        var hubTypes = typeof(RelayServicesHub).Assembly.GetTypes().Where(t => t.Namespace == typeof(RelayServicesHub).Namespace);
        Assert.All(hubTypes.SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)),
            m => Assert.DoesNotContain("Packet", m.Name));
        Assert.DoesNotContain(typeof(RelayServicesHub).Assembly.GetReferencedAssemblies(), a => a.Name == "RelayMessenger.Server.Services.History");
    }
}
