using Google.Protobuf;
using Meshtastic.Protobufs;
using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The notifications key in invite links, and the switch and key in saved channels and drafts.</summary>
public class PushInviteTests
{
    private const string Own = "AAECAwQFBgcICQoLDA0ODw==";

    private static ChannelConfig Ops(bool notify = false, string psk = Own) => new("Ops", psk, Notify: notify);

    private static string Url(string tail = "notify=1") => $"https://host/#channel={ChannelLink.Encode(Ops())}&{tail}";

    private static ChannelConfig Parsed(string input)
    {
        Assert.True(ChannelLink.TryParse(input, out var channels, out var error), error);
        return Assert.Single(channels);
    }

    // ---- Links: notify=1 ----

    [Fact]
    public void ChannelLink_ShareUrl_CarriesNotifyOne_WhenTheSharerHasNotificationsOn()
    {
        var url = ChannelLink.ShareUrl("https://host/?x=1#old", Ops(notify: true));

        Assert.Equal($"https://host/#channel={ChannelLink.Encode(Ops())}&notify=1", url);
        Assert.True(Parsed(url).Notify);
    }

    [Fact]
    public void ChannelLink_ShareUrl_HasNoNotify_WhenOffOrKeyless()
    {
        Assert.DoesNotContain("notify", ChannelLink.ShareUrl("https://host/", Ops()));
        Assert.DoesNotContain("notify", ChannelLink.ShareUrl("https://host/", Ops(notify: true, psk: "AA==")));
        Assert.False(Parsed(ChannelLink.ShareUrl("https://host/", Ops())).Notify);
    }

    [Theory]
    [InlineData("https://host/?channel={0}&notify=1")]
    [InlineData("https://host/#notify=1&channel={0}")]
    [InlineData("https://host/?notify=1#channel={0}")]
    [InlineData("channel={0}&notify=1")]
    [InlineData("#channel={0}&notify=1")]
    public void ChannelLink_ReadsNotifyFromEveryForm(string form)
        => Assert.True(Parsed(string.Format(form, ChannelLink.Encode(Ops()))).Notify);

    [Theory]
    [InlineData("notify=0")]
    [InlineData("notify=")]
    [InlineData("notify=yes")]
    [InlineData("push=abcdefghijklmnopqrst")]
    public void ChannelLink_AnythingButOne_LeavesTheSwitchAlone(string tail)
        => Assert.False(Parsed(Url(tail)).Notify);

    [Fact]
    public void ChannelLink_NotifyIsIgnored_OnAKeylessChannel()
    {
        var keyless = $"https://host/#channel={ChannelLink.Encode(Ops(psk: "AA=="))}&notify=1";
        Assert.False(Parsed(keyless).Notify);
    }

    [Fact]
    public void ChannelLink_SeveralChannels_IgnoreNotify()
    {
        var set = new ChannelSet();
        set.Settings.Add(new ChannelSettings { Name = "One", Psk = ByteString.CopyFrom(1) });
        set.Settings.Add(new ChannelSettings { Name = "Two", Psk = ByteString.CopyFrom(1) });
        var payload = Convert.ToBase64String(set.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.True(ChannelLink.TryParse($"https://host/#channel={payload}&notify=1", out var channels, out var error), error);

        Assert.Equal(2, channels.Count);
        Assert.All(channels, c => Assert.False(c.Notify));
    }

    [Theory]
    [InlineData("https://host/#channel=ABC&notify=1", "https://host/", "channel=ABC&notify=1")]
    [InlineData("https://host/?channel=ABC&notify=1", "https://host/", "channel=ABC&notify=1")]
    [InlineData("https://host/?a=1&notify=1#channel=ABC&x=2", "https://host/?a=1#x=2", "channel=ABC&notify=1")]
    [InlineData("https://host/#notify=1&x=1&channel=ABC&NOTIFY=0", "https://host/#x=1", "channel=ABC&notify=1")]
    [InlineData("https://host/#notify=1", "https://host/", "notify=1")]
    public void TryTakeFromUri_TakesNotifyOutOfTheAddress(string uri, string clean, string link)
    {
        Assert.True(ChannelLink.TryTakeFromUri(uri, out var taken, out var rest));
        Assert.Equal(clean, rest);
        Assert.Equal(link, taken);
    }

    [Fact]
    public void WhatTheAppTakesFromTheAddress_OffersTheChannelWithItsSwitchPreset()
    {
        Assert.True(ChannelLink.TryTakeFromUri(ChannelLink.ShareUrl("https://host/", Ops(notify: true)), out var link, out _));
        var invites = new ChannelInvites();

        Assert.True(invites.Offer(link));
        Assert.True(Assert.Single(invites.Pending!).Notify);
    }

    [Fact]
    public void ANotifyWithoutAChannel_IsAnUnreadableInvite()
    {
        Assert.True(ChannelLink.TryTakeFromUri("https://host/#notify=1", out var link, out var clean));
        Assert.DoesNotContain("notify", clean);
        Assert.False(new ChannelInvites().Offer(link));
    }

    // ---- The invite page's draft ----

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]   // the link says notify=1
    [InlineData(false, true, true)]  // already on
    [InlineData(false, false, false)]
    public void InviteDraft_SwitchStarts(bool offered, bool? savedNotify, bool expected)
        => Assert.Equal(expected, new NotifyDraft().NotifyFor(offered, savedNotify is { } n ? Ops(notify: n) : null));

    [Fact]
    public void InviteDraft_FlippingTheSwitchIsAnEdit_AndFlippingItBackIsNot()
    {
        var off = NotifyDraft.From(false, offered: true, existing: null);
        Assert.NotEqual(new NotifyDraft(), off);
        Assert.False(off.NotifyFor(true, null));

        Assert.Equal(new NotifyDraft(), NotifyDraft.From(true, true, null));
    }

    [Fact]
    public void InviteDraft_Untouched_FollowsTheChannelTheNamePicks()
    {
        var untouched = new NotifyDraft();
        Assert.True(untouched.NotifyFor(false, Ops(notify: true)));
        Assert.False(untouched.NotifyFor(false, null));
    }
}
