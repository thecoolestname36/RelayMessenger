using Google.Protobuf;
using Meshtastic.Protobufs;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The notifications key in invite links, and the switch and key in saved channels and drafts.</summary>
public class PushInviteTests
{
    private const string Stored = "mesh_channels";
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";
    private const string OtherPsk = "Dw4NDAsKCQgHBgUEAwIBAA==";
    private const string Key = "abcDEF0123456789-_xyzXYZ";
    private const string OtherKey = "zzzzzzzzzzzzzzzzzzzzzzzz";

    private readonly Dictionary<string, string> _store = new();
    private readonly ChannelService _channels;
    private int _writes;

    public PushInviteTests() => _channels = NewService();

    private ChannelService NewService()
    {
        var storage = new Mock<IStorageInterop>();
        storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; _writes++; return Task.CompletedTask; });
        return new ChannelService(storage.Object, NullLogger<ChannelService>.Instance);
    }

    private static ChannelConfig Ops(string? pushKey = null, bool notify = false) => new("Ops", Own, Notify: notify, PushKey: pushKey);

    private static string Url(string push) => $"https://host/#channel={ChannelLink.Encode(Ops())}&push={push}";

    private static ChannelConfig Parsed(string input)
    {
        Assert.True(ChannelLink.TryParse(input, out var channels, out var error), error);
        return Assert.Single(channels);
    }

    // ---- Links ----

    [Fact]
    public void ShareUrl_CarriesTheKeyInTheFragment_OutsideThePayload()
    {
        var url = ChannelLink.ShareUrl("https://host/?x=1#old", Ops(Key, notify: true));

        Assert.Equal($"https://host/#channel={ChannelLink.Encode(Ops())}&push={Key}", url);
        var read = Parsed(url);
        Assert.Equal(Key, read.PushKey);
        Assert.False(read.Notify); // the switch is never in a link
    }

    [Fact]
    public void WithoutAKey_TheLinkHasNoPush()
    {
        var url = ChannelLink.ShareUrl("https://host/", Ops());
        Assert.DoesNotContain("push", url);
        Assert.Null(Parsed(url).PushKey);
    }

    [Theory]
    [InlineData("https://host/?channel={0}&push={1}")]
    [InlineData("https://host/#push={1}&channel={0}")]
    [InlineData("https://host/?push={1}#channel={0}")]
    [InlineData("https://host/?channel={0}#push={1}")]
    [InlineData("channel={0}&push={1}")]
    [InlineData("#channel={0}&push={1}")]
    public void TryParse_ReadsTheKeyFromEveryForm(string form)
        => Assert.Equal(Key, Parsed(string.Format(form, ChannelLink.Encode(Ops()), Key)).PushKey);

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    public void TryParse_AcceptsTheShortestAndLongestKey(int length)
        => Assert.Equal(new string('k', length), Parsed(Url(new string('k', length))).PushKey);

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("abcdefghijklmno")] // 15
    [InlineData("abcdefghijklmnopabcdefghijklmnopabcdefghijklmnopabcdefghijklmnopa")] // 65
    [InlineData("abcdefghijklmnop+q")]
    [InlineData("abcdefghijklmnop%20q")]
    [InlineData("abcdefghijklmnop=")]
    public void AMalformedKey_MakesTheWholeLinkUnreadable(string push)
    {
        Assert.False(ChannelLink.TryParse(Url(push), out var channels, out var error));
        Assert.Empty(channels);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData(Key)]
    [InlineData("bad")]
    public void ALinkWithSeveralChannels_IgnoresPush(string push)
    {
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings { Name = "One", Psk = ByteString.CopyFrom(1) });
        set.Settings.Add(new ChannelSettings { Name = "Two", Psk = ByteString.CopyFrom(1) });
        var payload = Convert.ToBase64String(set.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.True(ChannelLink.TryParse($"https://host/#channel={payload}&push={push}", out var channels, out var error), error);

        Assert.Equal(2, channels.Count);
        Assert.All(channels, c => Assert.Null(c.PushKey));
    }

    [Theory]
    [InlineData("https://host/#channel=ABC&push=KEY", "https://host/", "channel=ABC&push=KEY")]
    [InlineData("https://host/?channel=ABC&push=KEY", "https://host/", "channel=ABC&push=KEY")]
    [InlineData("https://host/?a=1&push=KEY#channel=ABC&x=2", "https://host/?a=1#x=2", "channel=ABC&push=KEY")]
    [InlineData("https://host/#push=KEY&x=1&channel=ABC&PUSH=OTHER", "https://host/#x=1", "channel=ABC&push=KEY")]
    [InlineData("https://host/?push=OTHER#channel=ABC", "https://host/", "channel=ABC&push=OTHER")]
    [InlineData("https://host/#push=KEY", "https://host/", "push=KEY")]
    public void TryTakeFromUri_TakesEveryPushOutOfTheAddress(string uri, string clean, string link)
    {
        Assert.True(ChannelLink.TryTakeFromUri(uri, out var taken, out var rest));
        Assert.Equal(clean, rest);
        Assert.Equal(link, taken);
    }

    [Fact]
    public void WhatTheAppTakesFromTheAddress_OffersTheChannelWithItsKey()
    {
        Assert.True(ChannelLink.TryTakeFromUri(ChannelLink.ShareUrl("https://host/", Ops(Key)), out var link, out _));
        var invites = new ChannelInvites();

        Assert.True(invites.Offer(link));
        Assert.Equal(Key, Assert.Single(invites.Pending!).PushKey);
    }

    [Theory]
    [InlineData("https://host/#push=abcdefghijklmnopqrst")]
    [InlineData("https://host/#push=")]
    [InlineData("https://host/#channel=&push=abcdefghijklmnopqrst")]
    public void AKeyWithoutAChannel_IsAnUnreadableInvite(string uri)
    {
        Assert.True(ChannelLink.TryTakeFromUri(uri, out var link, out var clean));
        Assert.DoesNotContain("push", clean);
        Assert.False(new ChannelInvites().Offer(link));
    }

    // ---- Saved channels ----

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(Key, true)]
    [InlineData("short", false)]
    [InlineData("abcdefghijklmnop q", false)]
    public void TryValidate_ChecksTheKey(string? pushKey, bool valid)
        => Assert.Equal(valid, ChannelService.TryValidate(Ops(pushKey), out _));

    [Fact]
    public async Task AChannelSavedBeforeTheFieldsExisted_LoadsWithNotificationsOff()
    {
        _store[Stored] = """[{"Name":"A","Psk":"AQ==","PositionPrecision":13,"BroadcastPosition":false,"PositionRequests":false}]""";
        await _channels.LoadAsync();

        var c = Assert.Single(_channels.Configs);
        Assert.False(c.Notify);
        Assert.Null(c.PushKey);
    }

    [Fact]
    public async Task ABadStoredKey_IsDroppedAlone_AndTheChannelsStay()
    {
        _store[Stored] = """[{"Name":"A","Psk":"AQ==","Notify":true,"PushKey":"bad"},{"Name":"B","Psk":"AQ=="}]""";
        await _channels.LoadAsync();

        Assert.Equal(["A", "B"], _channels.Configs.Select(c => c.Name));
        Assert.Null(_channels.Configs[0].PushKey);
        Assert.False(_channels.Configs[0].Notify); // no key, so not on
    }

    [Fact]
    public async Task Join_StoresTheKey_AndSurvivesAReload()
    {
        await _channels.JoinAsync([Ops(Key)]);

        var reloaded = NewService();
        await reloaded.LoadAsync();
        Assert.Equal(Key, reloaded.Find("Ops")!.PushKey);
        Assert.False(reloaded.Find("Ops")!.Notify);
    }

    [Theory]
    [InlineData(OtherKey, OtherKey)]
    [InlineData(null, Key)] // an invite never removes a key
    public async Task Join_WithAnotherPsk_TakesTheLinksKey_AndKeepsTheSwitch(string? offered, string expected)
    {
        await _channels.SaveAsync([Ops(Key, notify: true)]);

        await _channels.JoinAsync([new ChannelConfig("Ops", OtherPsk, PushKey: offered)]);

        Assert.Equal(expected, _channels.Find("Ops")!.PushKey);
        Assert.True(_channels.Find("Ops")!.Notify);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(Key, true)]
    public async Task AJoinedChannel_TakesANewOrOtherKey_AndOnlyThat(string? saved, bool notify)
    {
        await _channels.SaveAsync([Ops(saved, notify)]);
        var offered = Ops(saved == Key ? OtherKey : Key);
        var changed = 0;
        _channels.OnChannelsChanged += () => changed++;

        Assert.True(await _channels.AddPushKeyFromLinkAsync(offered));

        Assert.Equal(Ops(offered.PushKey, notify), _channels.Find("Ops"));
        Assert.Equal(1, changed);
    }

    [Theory]
    [InlineData("Ops", Own, Key)]        // the same key
    [InlineData("Ops", Own, null)]       // a link without push
    [InlineData("Ops", OtherPsk, OtherKey)] // another PSK: the join flow asks first
    [InlineData("New", Own, OtherKey)]
    public async Task OtherLinks_ChangeNothingByThemselves(string name, string psk, string? pushKey)
    {
        await _channels.SaveAsync([Ops(Key, notify: true)]);
        _writes = 0;

        Assert.False(await _channels.AddPushKeyFromLinkAsync(new ChannelConfig(name, psk, PushKey: pushKey)));

        Assert.Equal(0, _writes);
        Assert.Equal(Ops(Key, notify: true), Assert.Single(_channels.Configs));
    }

    [Fact]
    public async Task APositionDifference_IsLeftToTheJoin()
    {
        await _channels.SaveAsync([Ops()]);
        Assert.False(await _channels.AddPushKeyFromLinkAsync(Ops(Key) with { PositionRequests = true }));
        Assert.Null(_channels.Find("Ops")!.PushKey);
    }

    [Fact]
    public async Task TheEditorsSave_KeepsTheSwitchAndKey_AcrossARenameAndRekey()
    {
        await _channels.SaveAsync([Ops()]);
        var opened = _channels.Find("Ops")!;
        // Saved by something else while the editor was open (a link's key): the draft does not know of it.
        await _channels.SetPushKeyAsync("Ops", Key);
        await _channels.SaveAsync([_channels.Find("Ops")! with { Notify = true }]);
        var draft = new ChannelConfig("Ops2", OtherPsk, opened.PositionPrecision);

        await _channels.SaveAsync([ChannelService.MergeStored(draft, _channels.Find("Ops"))], ("Ops", "Ops2"));

        var reloaded = NewService();
        await reloaded.LoadAsync();
        var saved = Assert.Single(reloaded.Configs);
        Assert.Equal(("Ops2", OtherPsk, true, Key), (saved.Name, saved.Psk, saved.Notify, saved.PushKey));
    }

    // ---- The invite page's draft ----

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]   // the link has a key and the permission is granted
    [InlineData(false, true, true)]  // already on
    [InlineData(false, false, false)]
    public void InviteDraft_SwitchStarts(bool startsOn, bool? savedNotify, bool expected)
        => Assert.Equal(expected, new NotifyDraft().NotifyFor(startsOn, savedNotify is { } n ? Ops(notify: n) : null));

    [Fact]
    public void InviteDraft_KeyIsTheLinks_ElseTheSavedOne()
    {
        var draft = new NotifyDraft();
        Assert.Equal(OtherKey, draft.KeyFor(OtherKey, Ops(Key)));
        Assert.Equal(Key, draft.KeyFor(null, Ops(Key)));
        Assert.Null(draft.KeyFor(null, null));
    }

    [Fact]
    public void InviteDraft_FlippingTheSwitchIsAnEdit_AndFlippingItBackIsNot()
    {
        var off = NotifyDraft.From(Ops(Key, notify: false), startsOn: true, offered: Key, existing: null);
        Assert.NotEqual(new NotifyDraft(), off);
        Assert.False(off.NotifyFor(true, null));
        Assert.Equal(Key, off.KeyFor(Key, null));

        Assert.Equal(new NotifyDraft(), NotifyDraft.From(Ops(Key, notify: true), true, Key, null));
    }

    [Fact]
    public void InviteDraft_AnEditedOrClearedKeyWins()
    {
        var edited = NotifyDraft.From(Ops(OtherKey), false, Key, null);
        Assert.Equal(OtherKey, edited.KeyFor(Key, null));

        var cleared = NotifyDraft.From(Ops(), false, Key, null);
        Assert.NotEqual(new NotifyDraft(), cleared);
        Assert.Null(cleared.KeyFor(Key, Ops(Key)));
    }

    [Fact]
    public void InviteDraft_Untouched_FollowsTheChannelTheNamePicks()
    {
        var switched = NotifyDraft.From(Ops(notify: true), false, null, null);
        Assert.Equal(Key, switched.KeyFor(null, Ops(Key)));

        var untouched = new NotifyDraft();
        Assert.True(untouched.NotifyFor(false, Ops(Key, notify: true)));
        Assert.False(untouched.NotifyFor(false, null));
    }
}
