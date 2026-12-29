using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Client.Shared;
using RelayMessenger.Client.Views.Settings;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Settings → Channels and "How you send", rendered for real (no browser): the order, the numbers and the controls the regression scripts find.</summary>
public class ChannelViewsTests
{
    private readonly ChannelService _channels = new(new Mock<IStorageInterop>().Object, NullLogger<ChannelService>.Instance);
    private readonly Mock<IMqttService> _mqtt = new();
    private readonly FakeRelayServices _services = new();
    private readonly FakeApprovals _approvals = new();

    private async Task<string> RenderAsync<T>(Dictionary<string, object?>? parameters = null) where T : IComponent
    {
        var storage = new Mock<IStorageInterop>().Object;
        var router = new MessageRouterService(_mqtt.Object, new NodeService(NullLogger<NodeService>.Instance), new MeshIdentityService(storage, NullLogger<MeshIdentityService>.Instance), _channels,
            NullLogger<MessageRouterService>.Instance, services: _services, approvals: _approvals);
        var identity = new MeshIdentityService(storage, NullLogger<MeshIdentityService>.Instance);
        var ids = new ConversationIds(_channels, identity, new NodeService(NullLogger<NodeService>.Instance), new ChannelKeyring());
        var services = new ServiceCollection().AddSingleton(_channels).AddSingleton(new ChannelKeyring()).AddSingleton(_mqtt.Object).AddSingleton(router).AddSingleton<AppNavigationState>()
            .AddSingleton<IRelayServicesClient>(_services).AddSingleton(new ApprovalsClient(_services, identity, _channels, ids, storage)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters ?? []))).ToHtmlString());
    }

    private async Task<string> SendingAsync(ChannelConfig channel)
    {
        await _channels.EnsureLoadedAsync();
        await _channels.SaveAsync([channel]);
        return await RenderAsync<ChannelSending>(new() { [nameof(ChannelSending.Channel)] = _channels.Configs[0] });
    }

    private Task<string> BroadcastRowAsync()
        => RenderAsync<BroadcastRow>(new() { [nameof(BroadcastRow.Key)] = ConversationKey.ForChannel("Ops"), [nameof(BroadcastRow.Name)] = "Ops" });

    private static string Tag(string html, string testId)
    {
        var at = html.IndexOf($"data-testid=\"{testId}\"", StringComparison.Ordinal);
        Assert.True(at >= 0, testId);
        return html[html.LastIndexOf('<', at)..(html.IndexOf('>', at) + 1)];
    }

    [Fact]
    public async Task HowYouSend_ShowsTheChoiceThatCounts_AndTheNumber()
    {
        var html = await SendingAsync(new ChannelConfig("Ops", "AQ=="));
        Assert.Contains("aria-checked=\"true\"", Tag(html, "channel-send-direct"));
        Assert.Contains("aria-checked=\"false\"", Tag(html, "channel-send-broadcast"));
        Assert.DoesNotContain("data-testid=\"channel-number\"", html); // only asked for once Broadcast is tapped
        Assert.DoesNotContain("channel-send-confirm", html);
        Assert.DoesNotContain("channel-direct-problem", html);

        html = await SendingAsync(new ChannelConfig("Ops", "AQ==").OnAir(3));
        Assert.Contains("aria-checked=\"true\"", Tag(html, "channel-send-broadcast"));
        Assert.Contains("data-testid=\"channel-number-value\">3<", html);

        html = await SendingAsync(new ChannelConfig("Ops", "AQ==").OnAir() with { Number = null }); // chosen, and sends Direct all the same
        Assert.Contains("aria-checked=\"true\"", Tag(html, "channel-send-direct"));
    }

    /// <summary>The user chose Broadcast and a relay asks for an approval: the page says that they send Direct until then, and how far it is.</summary>
    [Theory]
    [InlineData(ApprovalState.Pending, "Waiting for approval. You send Direct until it is approved.", false)]
    [InlineData(ApprovalState.Denied, "Not approved by the admin. You send Direct here.", true)]
    [InlineData(ApprovalState.Unknown, "Needs the admin&#x27;s approval. You send Direct until then.", true)]
    public async Task HowYouSend_SaysThatItIsDirect_UntilBroadcastIsApproved(ApprovalState state, string said, bool canAsk)
    {
        _mqtt.SetupGet(m => m.BroadcastNeedsApproval).Returns(true);
        _approvals.Set("Ops", state);
        var html = await SendingAsync(new ChannelConfig("Ops", "AQ==").OnAir(3));
        Assert.Contains("aria-checked=\"true\"", Tag(html, "channel-send-direct"));
        var row = await BroadcastRowAsync();
        Assert.Contains($"data-state=\"{state}\"", Tag(row, "channel-send-approval"));
        Assert.Contains(said, row);
        Assert.Equal(canAsk, row.Contains("channel-ask-admin"));

        _approvals.Set("Ops", ApprovalState.Approved, 3);
        html = await SendingAsync(new ChannelConfig("Ops", "AQ==").OnAir(3));
        Assert.Contains("aria-checked=\"true\"", Tag(html, "channel-send-broadcast"));
        Assert.DoesNotContain("channel-send-approval", await BroadcastRowAsync());
    }

    [Fact]
    public async Task HowYouSend_SaysWhenTheServerHoldsNoMoreChannels()
    {
        _mqtt.Setup(m => m.ChannelStatus(It.IsAny<string>())).Returns(WebChannelStatus.OverLimit);
        Assert.Contains("more channels than the server lets this app hold", await SendingAsync(new ChannelConfig("Ops", "AQ==")));
    }

    [Fact]
    public async Task TheChannelsPage_GoesByNumberThenName_WithTheDirectOnlyOnesBelow()
    {
        await _channels.EnsureLoadedAsync();
        await _channels.SaveAsync([new("Zulu", ""), new("Two", "", Number: 2), new("Bravo", "", Number: 0), new("Echo", ""), new("Alpha", "", Number: 0)]);
        var html = await RenderAsync<ChannelList>();

        int At(string text) => html.IndexOf(text, StringComparison.Ordinal);
        int[] order = [At(">Alpha<"), At(">Bravo<"), At(">Two<"), At("channels-direct-only"), At(">Echo<"), At(">Zulu<")];
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.Order(), order);
        Assert.InRange(At("Primary"), At(">Alpha<"), At(">Bravo<")); // one of them, though two have the lowest number
        Assert.Equal(At("Primary"), html.LastIndexOf("Primary", StringComparison.Ordinal));
        Assert.DoesNotContain("Drag", html, StringComparison.OrdinalIgnoreCase);
    }
}
