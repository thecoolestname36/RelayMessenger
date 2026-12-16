using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Moq;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared.Services;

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
            Hub = new RelayServicesHub(Trust, Limiter);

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

        var approved = new Harness();
        approved.Trust.Levels[approved.Who.Key] = TrustLevel.Approved;
        await approved.Hub.OnConnectedAsync();
        Assert.DoesNotContain(ServicesHub.AdminsGroup, approved.Groups);
    }

    [Fact]
    public async Task Watch_ReplacesTheConversationGroups_AndSkipsJunkAndSomeoneElsesDm()
    {
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var hiking = KeyedConversationId.ForChannel("Hiking", new byte[16]).ToString();
        var camping = KeyedConversationId.ForChannel("Camping", new byte[16]).ToString();
        var mine = KeyedConversationId.Direct(h.Who.Node, 0x1234).ToString();
        var theirs = KeyedConversationId.Direct(0x1111, 0x2222).ToString();

        await h.Hub.Watch([hiking, mine, theirs, "junk", ""]);
        Assert.Equal([ServicesHub.KeyGroup(h.Who.Key), ServicesHub.ConversationGroup(hiking), ServicesHub.ConversationGroup(mine)], h.Groups);

        await h.Hub.Watch([camping, hiking]); // replaces: mine is gone, camping added
        Assert.Equal(
            new[] { ServicesHub.KeyGroup(h.Who.Key), ServicesHub.ConversationGroup(hiking), ServicesHub.ConversationGroup(camping) }.Order(),
            h.Groups.Order());

        await h.Hub.Watch([]);
        Assert.Equal([ServicesHub.KeyGroup(h.Who.Key)], h.Groups);
    }

    [Fact]
    public async Task Watch_TakesAtMostTheConversationCap()
    {
        var h = new Harness();
        await h.Hub.OnConnectedAsync();
        var many = Enumerable.Range(0, ServicesLimits.MaxConversations + 50)
            .Select(i => KeyedConversationId.ForChannel("Chan" + i, new byte[16]).ToString()).ToArray();
        await h.Hub.Watch(many);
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
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns<string>(group =>
        {
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Returns<string, object?[], CancellationToken>((m, a, _) => { sent.Add((group, m, a)); return Task.CompletedTask; });
            return proxy.Object;
        });
        hub.SetupGet(h => h.Clients).Returns(clients.Object);
        IHubNotifier notifier = new HubNotifier(hub.Object);

        var conversation = KeyedConversationId.ForChannel("Hiking", new byte[16]);
        await notifier.AccessChangedAsync("KEY");
        await notifier.AdminChangedAsync(3);
        await notifier.StatusChangedAsync(conversation);

        Assert.Equal(
            [
                (ServicesHub.KeyGroup("KEY"), ServicesHub.AccessChanged, 0),
                (ServicesHub.AdminsGroup, ServicesHub.AdminChanged, 1),
                (ServicesHub.ConversationGroup(conversation.ToString()), ServicesHub.StatusChanged, 1),
            ],
            sent.Select(s => (s.Group, s.Method, s.Args.Length)));
        Assert.Equal(3, sent[1].Args[0]);
        Assert.Equal(conversation.ToString(), sent[2].Args[0]);
    }

    /// <summary>The hub only nudges: its one client-callable method takes ids, the notifier sends no bytes, no packet type exists in Common.</summary>
    [Fact]
    public void Hub_NeverCarriesPackets()
    {
        var hubMethods = typeof(RelayServicesHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType == typeof(Task) && m.Name is not ("OnConnectedAsync" or "OnDisconnectedAsync")).ToList();
        var watch = Assert.Single(hubMethods);
        Assert.Equal(ServicesHub.Watch, watch.Name);
        Assert.Equal([typeof(string[])], watch.GetParameters().Select(p => p.ParameterType));

        foreach (var method in typeof(IHubNotifier).GetMethods())
            Assert.All(method.GetParameters().Where(p => p.ParameterType != typeof(CancellationToken)),
                p => Assert.Contains(p.ParameterType, new[] { typeof(string), typeof(int), typeof(KeyedConversationId) }));

        // Nothing in Common's hub namespace refers to a packet or history type.
        var hubTypes = typeof(RelayServicesHub).Assembly.GetTypes().Where(t => t.Namespace == typeof(RelayServicesHub).Namespace);
        Assert.All(hubTypes.SelectMany(t => t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)),
            m => Assert.DoesNotContain("Packet", m.Name));
        Assert.DoesNotContain(typeof(RelayServicesHub).Assembly.GetReferencedAssemblies(), a => a.Name == "RelayMessenger.Server.Services.History");
    }
}
