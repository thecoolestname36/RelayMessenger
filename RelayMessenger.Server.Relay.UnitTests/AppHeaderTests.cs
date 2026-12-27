using System.Text;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Relay.UnitTests;

/// <summary>The app headers (docs/no-server-keys-plan.md §2.4, §2.6): kept from a proven web session, handed to service accounts only.</summary>
public class AppHeaderTests
{
    private static readonly string Key64 = new('a', 64);
    private static readonly string Sig88 = new('A', 88);

    private static (string, string)[] ChannelText() =>
        [(AppHeaders.Kind, AppHeaders.KindText), (AppHeaders.Channel, Key64), (AppHeaders.Signature, Sig88)];

    private static async Task PublishWithAsync(Probe from, string topic, uint node, uint id, params (string Name, string Value)[] props)
    {
        var channel = topic.Split('/')[4];
        var builder = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(TestEnvelope.Build(node, id, channel))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var (name, value) in props) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        await from.Client.PublishAsync(builder.Build());
    }

    private static string[] Names(Received m) => m.Props.Select(p => p.Name).Where(AppHeaders.IsAppOwned).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task AnAppHeader_ReachesAServiceAccount_AndNoOtherSession()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var webReceiver = await relay.WebAsync();
        var radio = await relay.RadioAsync();
        var service = await relay.ServiceAsync();
        foreach (var p in new[] { webReceiver, radio, service }) await p.SubscribeAsync();

        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1, ChannelText());
        foreach (var p in new[] { webReceiver, radio, service }) await p.WaitForMeshAsync(1);

        var seen = service.Mesh().Single();
        Assert.Equal(AppHeaders.KindText, seen.Get(AppHeaders.Kind));
        Assert.Equal(Key64, seen.Get(AppHeaders.Channel));
        Assert.Equal(Sig88, seen.Get(AppHeaders.Signature));
        Assert.Empty(Names(webReceiver.Mesh().Single()));
        Assert.Empty(Names(radio.Mesh().Single()));
        Assert.NotNull(webReceiver.Mesh().Single().RelayTime); // the stamps still reach everyone
    }

    [Theory]
    [InlineData(true)]  // the web receiver subscribed before the service account
    [InlineData(false)]
    public async Task TheSharedPropertyList_IsNotEdited(bool webFirst)
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var web1 = await relay.WebAsync();
        var web2 = await relay.WebAsync();
        var service = await relay.ServiceAsync();
        var order = webFirst ? new[] { web1, web2, service } : new[] { service, web1, web2 };
        foreach (var p in order) await p.SubscribeAsync();

        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1, ChannelText());
        foreach (var p in order) await p.WaitForMeshAsync(1);

        Assert.Equal([AppHeaders.Channel, AppHeaders.Kind, AppHeaders.Signature], Names(service.Mesh().Single()));
        Assert.Empty(Names(web1.Mesh().Single()));
        Assert.Empty(Names(web2.Mesh().Single()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnknownClientProperty_IsRemoved_OnEveryTopic(bool fromRadio)
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();
        var sender = fromRadio ? await relay.RadioAsync(version: MqttProtocolVersion.V500) : await relay.WebAsync(me);
        var props = new[] { ("x-keep", "1"), ("APP-KIND", "text"), ("app-other", "1"), ("app-", "1") };

        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1, props);
        if (fromRadio) // a web session publishes envelopes only
        {
            await PublishWithAsync(sender, "msh/US/2/json/LongFast/!gate", me.Node, 2, props);
            await PublishWithAsync(sender, "msh/US/2/stat/!gate", me.Node, 3, props);
        }
        await service.WaitForMeshAsync(fromRadio ? 3 : 1);

        Assert.All(service.Mesh(), m => Assert.DoesNotContain(m.Props, p => p.Name is "x-keep" or "APP-KIND" or "app-other" or "app-"));
    }

    [Fact]
    public async Task AnAppHeader_FromADeviceSession_IsRemoved()
    {
        await using var relay = await TestRelay.StartAsync();
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();
        var radio = await relay.RadioAsync(version: MqttProtocolVersion.V500);

        await PublishWithAsync(radio, TestRelay.TopicOf(), 7, 1, ChannelText());
        await service.WaitForMeshAsync(1);

        Assert.Empty(Names(service.Mesh().Single()));
        Assert.Equal(RelayProperties.SourceRadio, service.Mesh().Single().Source);
    }

    [Fact]
    public async Task AnAppHeader_FromAnUnprovenWebSession_IsRemoved()
    {
        await using var relay = await TestRelay.StartAsync();
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();
        var me = TestIdentity.Create();
        var impostor = await relay.WebAsync(TestIdentity.Create().Impersonating(me));

        await PublishWithAsync(impostor, TestRelay.TopicOf(), me.Node, 1, ChannelText());
        await service.WaitForMeshAsync(1);

        Assert.Empty(Names(service.Mesh().Single()));
    }

    [Fact]
    public async Task AnAppHeader_OnAWebTopic_IsRemoved()
    {
        await using var relay = await TestRelay.StartAsync();
        var a = TestIdentity.Create();
        var b = TestIdentity.Create();
        var sender = await relay.WebAsync(a);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync("web/1/dm/text/#");

        var builder = new MqttApplicationMessageBuilder().WithTopic($"web/1/dm/text/{Convert.ToHexString(b.PublicKey).ToLowerInvariant()}/{Convert.ToHexString(a.PublicKey).ToLowerInvariant()}")
            .WithPayload([1, 2, 3]).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        foreach (var (name, value) in ChannelText()) builder.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(value));
        await sender.Client.PublishAsync(builder.Build());
        for (var i = 0; i < 250 && service.Snapshot().Length < 1; i++) await Task.Delay(20);

        var got = service.Snapshot().Single();
        Assert.Empty(Names(got));
        Assert.Equal(RelayProperties.SourceWebProven, got.Source);
    }

    [Fact]
    public async Task AppTo_IsKeptOnPkiOnly_AndTheChannelHeadersOffIt()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();

        await PublishWithAsync(sender, TestRelay.TopicOf("PKI"), me.Node, 1, (AppHeaders.Kind, "text"), (AppHeaders.To, Key64), (AppHeaders.Channel, Key64), (AppHeaders.Signature, Sig88));
        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 2, (AppHeaders.Kind, "text"), (AppHeaders.To, Key64), (AppHeaders.Channel, Key64), (AppHeaders.Signature, Sig88));
        await service.WaitForMeshAsync(2);

        Assert.Equal([AppHeaders.Kind, AppHeaders.To], Names(service.Mesh().Single(m => m.Topic == TestRelay.TopicOf("PKI"))));
        Assert.Equal([AppHeaders.Channel, AppHeaders.Kind, AppHeaders.Signature], Names(service.Mesh().Single(m => m.Topic == TestRelay.TopicOf())));
    }

    [Fact]
    public async Task AppLink_IsKeptOnAMembersShareOnly_AndNoMemberIsHandedIt()
    {
        await using var relay = await TestRelay.StartAsync();
        var (ann, ben) = (TestIdentity.Create(), TestIdentity.Create());
        var hikers = WebDirect.Channel("Hikers");
        var (sender, member, service) = (await relay.WebAsync(ann), await relay.WebAsync(ben), await relay.ServiceAsync());
        await sender.JoinAsync(hikers);
        await member.JoinAsync(hikers);
        foreach (var kind in new[] { WebTopic.Share, WebTopic.Text }) await service.SubscribeAsync(WebTopic.ServiceFilter(WebTopic.Channel, kind));
        await service.SubscribeAsync();

        foreach (var kind in new[] { WebTopic.Share, WebTopic.Text })
        {
            var message = new MqttApplicationMessageBuilder().WithTopic(WebDirect.Topic(kind, hikers, ann).Topic).WithPayload(WebDirect.Payload())
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
            foreach (var name in new[] { AppHeaders.Link, AppHeaders.Kind, AppHeaders.To, AppHeaders.Channel }) message.WithUserProperty(name, (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(Key64));
            Assert.True((await sender.Client.PublishAsync(message.Build())).IsSuccess);
        }
        await PublishWithAsync(sender, TestRelay.TopicOf(), ann.Node, 1, (AppHeaders.Link, Key64));
        await member.WaitForWebAsync(2);
        await service.WaitForWebAsync(2);
        await service.WaitForMeshAsync(1);

        var share = service.WebMessages().Single(m => m.Topic.Contains("/share/"));
        Assert.Equal((Key64, Convert.ToBase64String(ann.PublicKey)), (share.Get(AppHeaders.Link), share.Get(RelayProperties.Key))); // who made the link is proven
        Assert.Equal([AppHeaders.Link], Names(share));
        Assert.Empty(Names(service.WebMessages().Single(m => m.Topic.Contains("/text/"))));
        Assert.Empty(Names(service.Mesh().Single()));
        Assert.All(member.WebMessages(), m => Assert.Empty(Names(m)));
    }

    [Fact]
    public async Task ALongOrRepeatedAppHeader_IsRemoved_AndThePublishPasses()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();

        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1,
            (AppHeaders.Kind, new string('t', AppHeaders.MaxKindLength + 1)), (AppHeaders.Channel, Key64 + "a"), (AppHeaders.Signature, Sig88));
        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 2,
            (AppHeaders.Kind, "text"), (AppHeaders.Kind, "text"), (AppHeaders.Channel, Key64));
        await service.WaitForMeshAsync(2);

        Assert.Equal([AppHeaders.Signature], Names(service.Mesh().Single(m => m.Id() == 1)));
        Assert.Equal([AppHeaders.Channel], Names(service.Mesh().Single(m => m.Id() == 2)));
    }

    [Fact]
    public async Task ManyRepeatedAppHeaders_AreRemoved_AndThePublishPasses()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();

        var props = Enumerable.Repeat((AppHeaders.Kind, AppHeaders.KindText), 10_000).Append((AppHeaders.Channel, Key64)).ToArray();
        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1, props);
        await service.WaitForMeshAsync(1);

        Assert.Equal([AppHeaders.Channel], Names(service.Mesh().Single()));
    }

    [Fact]
    public async Task RelayStamps_AreUnchanged()
    {
        await using var relay = await TestRelay.StartAsync();
        var me = TestIdentity.Create();
        var sender = await relay.WebAsync(me);
        var service = await relay.ServiceAsync();
        await service.SubscribeAsync();

        await PublishWithAsync(sender, TestRelay.TopicOf(), me.Node, 1, ChannelText());
        await service.WaitForMeshAsync(1);

        var got = service.Mesh().Single();
        Assert.Equal(RelayProperties.SourceWebProven, got.Source);
        Assert.Equal(me.PublicKeyBase64, got.Key);
        Assert.NotNull(got.RelayTime);
        Assert.Single(got.All(RelayProperties.Time));
        Assert.Equal(TestEnvelope.Build(me.Node, 1), got.Payload); // payload untouched
    }
}
