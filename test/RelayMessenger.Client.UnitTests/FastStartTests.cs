using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Views;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A start draws the conversation list as it was saved, and reads nodes and messages, and connects, after that.</summary>
public class FastStartTests
{
    private readonly FakeRelay _relay = new();

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>Ann with a message of Bob's and an empty channel, her page loaded again, and the messages not read yet.</summary>
    private async Task<(DirectPeer Ann, ConversationKey Bob)> StartingAsync(bool withList = true)
    {
        var ann = await DirectPeer.StartAsync(_relay, "Ann");
        var bob = await DirectPeer.StartAsync(_relay, "Bobby");
        ann.Know(bob); bob.Know(ann); ann.OpenThread(bob); bob.OpenThread(ann);
        await bob.Router.SendDirectTextAsync(ann.Me.NodeNum, "see you there");
        await Until(() => ann.Thread(bob).Count == 1);
        if (withList) await ann.Conversations.SaveListAsync();
        ann.Store.Reading = new TaskCompletionSource();
        await ann.ReloadAsync(start: false);
        return (ann, ConversationKey.ForDirect(bob.Me.NodeNum));
    }

    [Fact]
    public async Task TheListIsThere_BeforeTheMessagesAreRead_AndIsTheRealOneAfterwards()
    {
        var (ann, bob) = await StartingAsync();
        var start = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(ann.Router.IsRestored);
        Assert.Empty(ann.Conversations.GetMessages(bob));
        var early = ann.Conversations.GetConversations();
        Assert.Equal(["Bobby", "LongFast"], early.Select(c => c.Title));
        Assert.Equal(("Bobby: see you there", 1), (early[0].Subtitle, early[0].UnreadCount));
        Assert.Equal(("Bobby", "Bobb", 1), (ann.Conversations.TitleFor(bob), ann.Conversations.ShortNameOf(bob.DirectNode!.Value), ann.Conversations.TotalUnread));

        ann.Store.Reading!.SetResult();
        await start;
        Assert.True(ann.Router.IsRestored);
        Assert.Equal(early, ann.Conversations.GetConversations());
        ann.Conversations.MarkRead(bob);
        Assert.Equal(0, ann.Conversations.GetConversations()[0].UnreadCount); // the saved list counts no longer
    }

    [Fact]
    public async Task WithoutASavedList_TheFirstScreenWaitsForTheMessages()
    {
        var (ann, bob) = await StartingAsync(withList: false);
        var start = ann.Router.StartAsync();
        await Task.Delay(50);
        Assert.False(ann.Router.WhenListReadyAsync().IsCompleted);

        ann.Store.Reading!.SetResult();
        await start;
        Assert.True(ann.Router.WhenListReadyAsync().IsCompleted);
        Assert.Contains(ann.Conversations.GetConversations(), c => c.Key == bob);
    }

    [Fact]
    public async Task TheChannelsSayWhichChannelsThereAre_NotTheSavedList()
    {
        var (ann, _) = await StartingAsync();
        await ann.List.SaveAsync([new("c:Gone", "Gone", "x: y", 5, 1, null)]);
        _ = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(["LongFast"], ann.Conversations.GetConversations().Select(c => c.Title));
    }

    [Fact]
    public async Task TheLaterLibraries_AreFetchedOnceTheListIsDrawn_AndTheRelayDoesNotWaitForThem()
    {
        var (ann, _) = await StartingAsync();
        ann.Libraries.Setup(l => l.LoadAsync()).Returns(new TaskCompletionSource().Task).Callback(() => Assert.True(ann.Router.WhenListReadyAsync().IsCompleted));
        ann.Store.Reading!.SetResult();
        await ann.Router.StartAsync().WaitAsync(TimeSpan.FromSeconds(3));
        ann.Libraries.Verify(l => l.LoadAsync(), Times.AtLeastOnce);
        ann.Mqtt.Verify(m => m.ConnectAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhatIsDeleted_LeavesTheSavedListAtOnce()
    {
        var (ann, bob) = await StartingAsync();
        Assert.Contains("see you there", ann.Storage[SavedList.StorageKey]);
        ann.Store.Reading!.SetResult();
        await ann.Router.StartAsync();

        ann.Conversations.DeleteMessages(ann.Conversations.GetMessages(bob));
        Assert.DoesNotContain("see you there", ann.Storage[SavedList.StorageKey]);
        ann.Conversations.DeleteConversations([bob]);
        Assert.DoesNotContain("Bobby", ann.Storage[SavedList.StorageKey]);
    }

    [Fact]
    public async Task AChange_IsSaved_ByItselfAndWhenThePageIsHidden_ButNotWhileTheMessagesAreStillBeingRead()
    {
        var (ann, bob) = await StartingAsync();
        var before = ann.Storage[SavedList.StorageKey];
        var start = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await ann.Conversations.SaveListAsync();
        Assert.Equal(before, ann.Storage[SavedList.StorageKey]);

        ann.Store.Reading!.SetResult();
        await start;
        ann.Conversations.MarkRead(bob);
        await Until(() => ann.Storage[SavedList.StorageKey] is var now && now != before && now.Contains("see you there"));
    }

    [Theory, InlineData("not json"), InlineData("{}"), InlineData("""{"Cards":[]}"""), InlineData("""{"Cards":[{"Id":"what?"}]}"""), InlineData("""{"Cards":7}""")]
    public async Task AListThatCannotBeUsed_IsAsNone(string saved)
    {
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(SavedList.StorageKey)).ReturnsAsync(saved);
        var list = new SavedList(storage.Object, new JsonRows(storage.Object), NullLogger<SavedList>.Instance);
        Assert.False(await list.ReadAsync());
        Assert.Null(list.Cards);
    }

    [Fact]
    public async Task AListThatDidNotChange_IsNotWrittenAgain()
    {
        var storage = new Mock<IStorageInterop>();
        var list = new SavedList(storage.Object, new JsonRows(storage.Object));
        await list.SaveAsync([new("c:Ridge", "Ridge", "Ann: hi", 5, 1, null)]);
        await list.SaveAsync([new("c:Ridge", "Ridge", "Ann: hi", 5, 1, null)]);
        storage.Verify(s => s.SetItemAsync(SavedList.StorageKey, It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task AChatOpenedBeforeItsMessagesAreRead_IsOutlined_AndNothingCanBeSentYet()
    {
        var (ann, bob) = await StartingAsync();
        var start = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var host = new ViewHost();
        host.Nav.OpenConversation(bob);

        var early = await host.RenderAsync<ConversationsView>(ann);
        Assert.Contains("thread-skeleton", early);
        Assert.DoesNotContain("conv-text", early);
        Assert.DoesNotContain("conv-blocked", early); // their key is not read yet: no reason to say it is missing
        Assert.Matches(new Regex("class=\"conv-send[^>]*disabled", RegexOptions.Singleline), early);

        ann.Store.Reading!.SetResult();
        await start;
        var after = await host.RenderAsync<ConversationsView>(ann);
        Assert.DoesNotContain("thread-skeleton", after);
        Assert.Contains("see you there", after);
    }

    [Fact]
    public void TheProjectAndTheCode_NameTheSameLaterLibraries()
    {
        var project = File.ReadAllText(Path.Combine(ClientFolder(), "RelayMessenger.Client.csproj"));
        var marked = Regex.Matches(project, "<BlazorWebAssemblyLazyLoad Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(LaterLibraries.Names.Order(), marked.Order());
    }

    /// <summary>Whoever uses a type of a later library must wait for it first. These two do; a third one has to, as well.</summary>
    [Fact]
    public void OnlyWhoWaitsForThem_UsesTheLaterLibraries()
    {
        var uses = Directory.EnumerateFiles(ClientFolder(), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"^\s*@?using (static )?(Microsoft\.AspNetCore\.(SignalR|Http\.Connections|Connections)|System\.Xml)\b", RegexOptions.Multiline))
            .Select(Path.GetFileName).Order();
        Assert.Equal(["KmlParser.cs", "SignalRServicesHubLink.cs"], uses);
    }

    private static string ClientFolder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "RelayMessenger.Client");

    // ---- What deletes or confirms waits for what is still being read (finding of 2026-12-28) ----

    /// <summary>Ann, with Bobby's chat read and Sam's request waiting. Her app starts again, and the messages are not read yet.</summary>
    private async Task<(DirectPeer Ann, DirectPeer Bob, DirectPeer Sam, Task Start)> WithARequestAsync()
    {
        var (ann, bob, sam) = (await DirectPeer.StartAsync(_relay, "Ann"), await DirectPeer.StartAsync(_relay, "Bobby"), await DirectPeer.StartAsync(_relay, "Sam"));
        ann.Know(bob); bob.Know(ann); ann.OpenThread(bob); bob.OpenThread(ann);
        sam.Know(ann); sam.OpenThread(ann);
        await bob.Router.SendDirectTextAsync(ann.Me.NodeNum, "see you there");
        await sam.Router.SendDirectTextAsync(ann.Me.NodeNum, "hello, do you know me?");
        await Until(() => ann.Thread(bob).Count == 1 && ann.Conversations.IsRequest(sam.Me.NodeNum) && ann.Thread(sam).Count == 1);
        ann.Conversations.MarkRead(ConversationKey.ForDirect(bob.Me.NodeNum));
        await ann.Conversations.SaveListAsync();
        ann.Store.Reading = new TaskCompletionSource();
        await ann.ReloadAsync(start: false);
        var start = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(ann.Router.IsRestored);
        return (ann, bob, sam, start);
    }

    private static int UnreadOf(DirectPeer ann, DirectPeer peer) => ann.Conversations.GetConversations().SingleOrDefault(c => c.Key == ConversationKey.ForDirect(peer.Me.NodeNum))?.UnreadCount ?? -1;

    [Fact]
    public async Task ARequestDeniedWhileTheMessagesAreRead_StaysDenied_AndTheOtherChatsStayRead()
    {
        var (ann, bob, sam, start) = await WithARequestAsync();
        var deny = ann.Conversations.DenyRequestAsync(sam.Me.NodeNum);
        Assert.False(deny.IsCompleted);
        ann.Store.Reading!.SetResult();
        await start; await deny;
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(ann.Thread(sam));
            Assert.False(ann.Conversations.IsRequest(sam.Me.NodeNum));
            Assert.Equal((-1, 0), (UnreadOf(ann, sam), UnreadOf(ann, bob)));
            ann.Store.Reading = null;
            await ann.ReloadAsync(); // and at the next start
        }
    }

    [Fact]
    public async Task ARequestApprovedWhileTheMessagesAreRead_IsConfirmedToItsSender()
    {
        var (ann, _, sam, start) = await WithARequestAsync();
        var approve = ann.Conversations.ApproveRequestAsync(sam.Me.NodeNum);
        ann.Store.Reading!.SetResult();
        await start; await approve;
        await Until(() => sam.Thread(ann).Single().Receipt == Receipt.Delivered);
        Assert.False(ann.Conversations.IsRequest(sam.Me.NodeNum));
    }

    [Fact]
    public async Task AChannelReplacedWhileTheMessagesAreRead_DoesNotGetTheOldOnesMessages()
    {
        var ann = await DirectPeer.StartAsync(_relay, "Ann");
        await ann.Channels.JoinAsync([new ChannelConfig("Hikers", Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }))]);
        await ann.Router.SendTextAsync("in the old one", "Hikers");
        await ann.Router.SendTextAsync("elsewhere", "LongFast");
        await ann.Conversations.SaveListAsync();
        ann.Store.Reading = new TaskCompletionSource();
        await ann.ReloadAsync(start: false);
        var start = ann.Router.StartAsync();
        await ann.Router.WhenListReadyAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await ann.Channels.JoinAsync([new ChannelConfig("Hikers", Convert.ToBase64String(new byte[] { 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9 }))], replace: true);
        ann.Store.Reading!.SetResult();
        await start;
        await Until(() => ann.Channel("Hikers").Count == 0);
        Assert.Single(ann.Channel("LongFast"));
        ann.Store.Reading = null;
        await ann.ReloadAsync();
        Assert.Empty(ann.Channel("Hikers"));
    }

    [Fact]
    public async Task TheAnswerToARequest_IsAnOutline_UntilItCanBeGiven()
    {
        var (ann, _, sam, start) = await WithARequestAsync();
        var view = new ViewHost();
        view.Nav.OpenConversation(ConversationKey.ForDirect(sam.Me.NodeNum));
        var html = await view.RenderAsync<ConversationsView>(ann);
        Assert.Contains("data-testid=\"request-skeleton\"", html);
        Assert.DoesNotContain("request-deny", html);
        Assert.DoesNotContain("request-approve", html);
        ann.Store.Reading!.SetResult();
        await start;
        html = await view.RenderAsync<ConversationsView>(ann);
        Assert.DoesNotContain("request-skeleton", html);
        Assert.Contains("request-deny", html);
        Assert.Contains("request-approve", html);
    }
}
