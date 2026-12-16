using System.Collections.Concurrent;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet;
using MQTTnet.Formatter;
using RelayMessenger.Shared;

namespace RelayMessenger.Push.UnitTests;

/// <summary>The service against the relay's MQTT side, with the relay's own guards.</summary>
public class RelayConnectionTests
{
    private const string MediumFastFilter = "msh/US/2/e/MediumFast/#";
    private const string HikingFilter = "msh/US/2/e/Hiking/#";

    private static string[] Filters(TestRelay relay) => relay.Subscriptions.Where(s => s.ClientId.StartsWith("relay-push-")).Select(s => s.Filter).ToArray();

    [Fact]
    public async Task ConnectsAsAnAnonymousWebClient_AndSubscribesOnlyTheConfiguredChannels_AlsoAfterAReconnect()
    {
        await using var relay = await TestRelay.StartAsync();
        await using var push = await TestPush.StartAsync(relay.Url);
        await Wait.UntilAsync(() => Filters(relay).Length >= 2, "the subscription");

        var connect = Assert.Single(relay.Connects);
        Assert.StartsWith("relay-push-", connect.ClientId);
        Assert.True(string.IsNullOrEmpty(connect.UserName));
        Assert.Equal(RelayProtocol.AuthMethod, connect.AuthMethod);
        Assert.True(connect.AuthData is null or { Length: 0 });
        Assert.Equal(30, connect.KeepAlive);
        Assert.Equal([MediumFastFilter, HikingFilter], Filters(relay));

        await relay.Server.DisconnectClientAsync(connect.ClientId, new());
        await Wait.UntilAsync(() => Filters(relay).Length >= 4, "the subscription after the reconnect");
        Assert.Equal([MediumFastFilter, HikingFilter, MediumFastFilter, HikingFilter], Filters(relay));
        await Wait.UntilAsync(() => push.Logs.Messages.Any(m => m.StartsWith("Connected to the relay again after")), "the gap in the log");
        Assert.Contains(push.Logs.Messages, m => m.StartsWith("Disconnected from the relay after"));
        Assert.Empty(relay.Publishes);
    }

    [Fact]
    public async Task ARadiosText_ReachesTheBrowser_AsAKindAndAChannelNameOnly_AndNothingIsEverPublished()
    {
        await using var relay = await TestRelay.StartAsync();
        await using var push = await TestPush.StartAsync(relay.Url);
        await Wait.UntilAsync(() => Filters(relay).Length == 2, "the subscription");
        var browser = new TestBrowser();
        Assert.Equal(HttpStatusCode.OK, (await browser.SubscribeAsync(push, c => TestBrowser.Channel(c))).StatusCode);

        using var radio = await relay.ConnectRadioAsync();
        await radio.PublishBinaryAsync(Mesh.Topic("Other"), Mesh.Envelope(id: 1));
        await radio.PublishBinaryAsync(Mesh.Topic("PKI"), Mesh.Envelope(id: 2));
        await radio.PublishBinaryAsync(Mesh.Topic(), Mesh.Envelope(id: 3, text: "meet at the hut"));
        await radio.PublishBinaryAsync(Mesh.Topic(), Mesh.Envelope(id: 3, text: "meet at the hut")); // another gateway
        await Wait.UntilAsync(() => !push.Pushes.Requests.IsEmpty, "the push");
        await Task.Delay(300);

        var request = Assert.Single(push.Pushes.Requests);
        Assert.Equal(browser.Endpoint, request.Uri.AbsoluteUri);
        Assert.Equal("3600", request.Headers["TTL"]);
        Assert.Equal("high", request.Headers["Urgency"]);
        Assert.Equal("aes128gcm", request.Headers["Content-Encoding"]);
        Assert.Equal(PushSender.Topic("text", "MediumFast"), request.Headers["Topic"]);
        Assert.StartsWith("vapid t=", request.Headers["Authorization"]);
        Assert.Equal("""{"v":1,"kind":"text","channel":"MediumFast"}""", Encoding.UTF8.GetString(browser.Decrypt(request.Body)));
        Assert.DoesNotContain(push.Logs.Messages, m => m.Contains("meet at the hut"));

        // Only the radio ever published; the service subscribes and nothing else.
        Assert.All(relay.Publishes, p => Assert.Equal("radio-1", p.ClientId));
    }

    [Fact]
    public async Task AnEndpointThePushServiceNoLongerKnows_IsDeleted()
    {
        await using var relay = await TestRelay.StartAsync();
        await using var push = await TestPush.StartAsync(relay.Url);
        await Wait.UntilAsync(() => Filters(relay).Length == 2, "the subscription");
        push.Pushes.Status = HttpStatusCode.Gone;
        await new TestBrowser().SubscribeAsync(push, c => TestBrowser.Channel(c));
        Assert.Single(push.Store.All());

        using var radio = await relay.ConnectRadioAsync();
        await radio.PublishBinaryAsync(Mesh.Topic(), Mesh.Envelope());
        await Wait.UntilAsync(() => push.Store.All().Length == 0, "the endpoint to be dropped");
    }

    [Fact]
    public async Task BacksOff_FromOneSecondDoublingToThirty()
    {
        var delays = new ConcurrentQueue<TimeSpan>();
        using var subscriber = new RelaySubscriber(new Uri("ws://127.0.0.1:1/msh"), [MediumFastFilter], (_, _) => { }, NullLogger.Instance,
            (delay, ct) =>
            {
                delays.Enqueue(delay);
                return delays.Count < 7 ? Task.CompletedTask : Task.Delay(Timeout.InfiniteTimeSpan, ct);
            });
        await subscriber.StartAsync(default);
        await Wait.UntilAsync(() => delays.Count >= 7, "seven attempts");
        await subscriber.StopAsync(default);
        Assert.Equal([1, 2, 4, 8, 16, 30, 30], delays.Select(d => (int)d.TotalSeconds));
    }

    [Fact]
    public void TheConnection_HasNoLoginAndNoWill()
    {
        using var subscriber = new RelaySubscriber(new Uri("wss://relay.example.com/msh"), [MediumFastFilter], (_, _) => { }, NullLogger.Instance);
        var options = subscriber.BuildOptions();
        Assert.Null(options.Credentials);
        Assert.Null(options.WillTopic); // a will would be a publish
        Assert.Equal(MqttProtocolVersion.V500, options.ProtocolVersion);
        Assert.Equal(RelayProtocol.AuthMethod, options.AuthenticationMethod);
        Assert.Equal(TimeSpan.FromSeconds(30), options.KeepAlivePeriod);
    }

    /// <summary>The service's code refers to no publish method or publish message of MQTTnet at all.</summary>
    [Fact]
    public void TheAssembly_NeverRefersToAPublish()
    {
        using var file = File.OpenRead(typeof(RelaySubscriber).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var members = metadata.MemberReferences.Select(h => metadata.GetString(metadata.GetMemberReference(h).Name)).ToList();
        var types = metadata.TypeReferences.Select(h => metadata.GetString(metadata.GetTypeReference(h).Name)).ToList();
        Assert.Contains("SubscribeAsync", members); // the check sees MQTTnet calls
        Assert.DoesNotContain(members, m => m.Contains("Publish", StringComparison.OrdinalIgnoreCase) || m.Contains("Enqueue") && m.Contains("Message"));
        Assert.DoesNotContain(members, m => m.StartsWith("WithWill", StringComparison.Ordinal));
        Assert.DoesNotContain(types, t => t.Contains("MqttApplicationMessageBuilder") || t.Contains("ManagedMqttClient"));
    }
}
