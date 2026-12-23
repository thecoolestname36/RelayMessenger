using Microsoft.AspNetCore.Components;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Views;
using RelayMessenger.Client.Views.Settings;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What a thread, a message's settings and the user's settings say about sending, rendered for real (no browser), with the controls the regression scripts find.</summary>
public class SendingViewsTests
{
    private readonly FakeRelay _relay = new();
    private readonly ViewHost _view = new();
    private AppNavigationState _nav => _view.Nav;

    private Task<string> RenderAsync<T>(DirectPeer a) where T : IComponent => _view.RenderAsync<T>(a);

    private static MeshIdentity KnownRadio(DirectPeer a)
    {
        var radio = MeshPacketCodecTests.NewIdentity();
        a.Nodes.UpdateUser(new MeshUser(radio.NodeNum, "Summit", "SUM", radio.PublicKey, "X", DateTime.UtcNow), channel: "LongFast");
        return radio;
    }

    private static bool Has(string html, string testId) => html.Contains($"data-testid=\"{testId}\"");

    private static bool FieldIsClosed(string html)
    {
        var at = html.IndexOf("<textarea", StringComparison.Ordinal);
        return html[at..html.IndexOf('>', at)].Contains("disabled");
    }

    [Fact]
    public async Task TheTextFieldOfAMessageWithARadio_IsClosedUntilAnAdminApproves_AndSaysWhatToDo()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var radio = KnownRadio(a);
        var conversation = ConversationKey.ForDirect(radio.NodeNum);
        a.Approvals.Set(conversation, ApprovalState.None);
        _nav.OpenConversation(conversation);

        var html = await RenderAsync<ConversationsView>(a);
        Assert.True(FieldIsClosed(html));
        Assert.Contains("Messages to Summit go over the mesh. An admin has to approve that.", html);
        Assert.True(Has(html, "conv-ask-admin"));
        Assert.False(Has(html, "conv-switch-direct")); // a radio has no other way

        a.Approvals.Set(conversation, ApprovalState.Pending);
        html = await RenderAsync<ConversationsView>(a);
        Assert.Contains("Waiting for approval", html);
        Assert.False(Has(html, "conv-ask-admin"));

        a.Nodes.NoteSeenOnWeb(radio.NodeNum, radio.PublicKey, 1); // they have the web app as well
        await a.Delivery.KeepModeAsync(radio.NodeNum, DeliveryMode.Broadcast);
        Assert.True(Has(await RenderAsync<ConversationsView>(a), "conv-switch-direct"));

        a.Approvals.Set(conversation, ApprovalState.Approved);
        html = await RenderAsync<ConversationsView>(a);
        Assert.False(FieldIsClosed(html));
        Assert.False(Has(html, "conv-blocked"));
    }

    [Fact]
    public async Task AnAppThatCannotAsk_SaysSo_InPlaceOfTheButton()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann"); // without an address of Relay Services
        a.NeedsApproval = true;
        _nav.OpenConversation(ConversationKey.ForDirect(KnownRadio(a).NodeNum));
        var html = await RenderAsync<ConversationsView>(a);
        Assert.Contains(SendBlockText.CannotAsk, html);
        Assert.False(Has(html, "conv-ask-admin"));
    }

    [Fact]
    public async Task ABroadcastThatWentDirect_SaysSoOnItsStatusLine_AndThePillShowsHowTheNextOneGoes()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        a.Approvals.Set("LongFast", ApprovalState.Approved, 0);
        a.Refuses = BroadcastRefusal.Unchecked;
        await a.Router.SendTextAsync("hello", "LongFast");
        await EverythingTheAppSends.SettledAsync(a);
        _nav.OpenConversation(ConversationKey.ForChannel("LongFast"));

        var html = await RenderAsync<ConversationsView>(a);
        Assert.Contains("Broadcast failed, sent Direct", html);
        Assert.Contains("data-status=\"FellBack\"", html);
        Assert.Contains("data-testid=\"channel-settings-button\" data-mode=\"broadcast\"", html);
        a.Approvals.Set("LongFast", ApprovalState.Denied);
        Assert.Contains("data-testid=\"channel-settings-button\" data-mode=\"direct\"", await RenderAsync<ConversationsView>(a));
    }

    [Fact]
    public async Task AMessagesSettings_SayHowFarTheApprovalIs()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", needsApproval: true);
        var radio = KnownRadio(a);
        a.Router.OpenThread(radio.NodeNum);
        a.Approvals.Set(ConversationKey.ForDirect(radio.NodeNum), ApprovalState.Denied);
        _nav.OpenDirectSettings(radio.NodeNum);
        var html = await RenderAsync<DirectSettings>(a);
        Assert.Contains("Not approved by the admin", html);
        Assert.True(Has(html, "direct-ask-admin"));

        a.NeedsApproval = false; // a relay alone: nothing about approval shows
        Assert.False(Has(await RenderAsync<DirectSettings>(a), "direct-approval"));
    }

    [Fact]
    public async Task TheUsersSettings_SayWhereAnAnnounceWent()
    {
        var a = await DirectPeer.StartAsync(_relay, "Ann", announced: false);
        await a.Channels.SaveAsync([.. a.Channels.Configs, new ChannelConfig("Quiet", "")]);
        var html = await RenderAsync<UserSettings>(a);
        Assert.True(Has(html, "user-not-announced"));
        Assert.False(Has(html, "user-announced"));

        await a.Router.AnnounceNodeAsync();
        await EverythingTheAppSends.SettledAsync(a);
        html = await RenderAsync<UserSettings>(a);
        Assert.Contains("LongFast: sent on Broadcast", html);
        Assert.Contains("Quiet: sent Direct, to web apps", html);
        Assert.False(Has(html, "user-not-announced"));
    }
}
