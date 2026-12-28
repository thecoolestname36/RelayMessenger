using System.Text.Json;
using System.Text.Json.Nodes;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;
using RelayMessenger.Client.Services.Notifications;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>What the app saves is read and written by code prepared at build time (<see cref="AppJson"/>): it must be the JSON it has always been.</summary>
public class AppJsonTests
{
    private static readonly byte[] Bytes = [1, 2, 250];

    public static TheoryData<object> Saved => new()
    {
        new MeshIdentityService.StoredIdentity("Ann \"A\" Ünal", "ANN", "a+/b="),
        new NodeService.DbFile { Version = 2, Nodes = [new() { Num = 1 }, new() { Num = uint.MaxValue, LongName = "L", Key = Bytes, HeardOn = ["a", "b"], Positions = [new() { Lat = -1.5, Dm = true }] }], Waypoints = [new() { Id = 4, Name = "Camp" }] },
        new Dictionary<string, Dictionary<string, DeliveryModeService.Entry>> { ["1"] = new() { ["2"] = new() { Mode = DeliveryMode.Broadcast, KnowsUs = true, WaitingSinceMs = 5 }, ["3"] = new() } },
        new ApprovalsClient.Saved("https://services.test", "key", new() { ["dc:1"] = new("approved", 3, true, "!1", true, 4, 5), ["dc:2"] = new(null) }),
        new MessageRouterService.SavedHeld[] { new("t", Bytes, 5), new("u", Bytes, null, 7, Bytes) }, // a key that is null must stay null: it says whether the sender is on the web app
        new List<ChannelConfig> { new("LongFast", "AQ=="), new("Ridge", "", 32, true, true, false, true, 4, DeliveryMode.Broadcast, true, "link") },
        new List<SentPosition> { new("k", 1.25, -2.5, 13, new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero)) },
        new LocationSharingService.StoredPreference(true, true, 5, false, 100, 30, true),
        new List<PinEntry> { new(1, 2, [new PinPlace("Ridge", "h", null, 3, 4), new PinPlace(null, null, 5, 6, 7, 8, DeliveryMode.Broadcast, OnWeb: true)]) },
        new MessageArchive.Meta { Read = new() { ["c:Ridge"] = 5 }, Tombstones = new() { Keys = [[1, 2]], UpTo = new() { ["d:3"] = 4 }, All = 5 } },
        new MessageArchive.Meta { Trimmed = ["c:Ridge"] },
        new SavedList.Saved([new("c:Ridge", "Ridge", "Ann: hi", 5, 2, null), new("d:3", "Ann", null, null, 0, "ANN")]),
        new ChatEntry[] { new("dm:3", null, true), new("dc:1", "Ridge", false) },
        new Dictionary<string, string> { ["dc:1"] = "Ann|ANN" },
        new[] { "a", "b" },
    };

    [Theory, MemberData(nameof(Saved))]
    public void WhatTheAppSaves_IsPrepared_AndIsTheSameJsonAsByReflection(object saved)
    {
        var type = saved.GetType();
        Assert.True(AppJson.Default.GetTypeInfo(type) is not null, $"[JsonSerializable(typeof({type}))] is missing in AppJson: each start would work it out by reflection again.");

        var json = JsonSerializer.Serialize(saved, type);
        Assert.Equal(json, JsonSerializer.Serialize(saved, type, AppJson.Plain));
        Assert.Equal(json, JsonSerializer.Serialize(JsonSerializer.Deserialize(json, type, AppJson.Plain), type));
    }

    [Fact]
    public void AStoredMessage_ReadAsARow_IsTheSame_InEveryField()
    {
        StoredMessage[] stored =
        [
            new(1, 2, 3, "Ann", "hi", "Ridge", false, false, 4, false),
            new(uint.MaxValue, 6, 7, "", "Grüße 👍", null, true, true, 1_798_000_000_123, true, 9, "c2VhbGVk", DeliveryMode.Direct, Receipt.NeedsKey, 10, true, BroadcastRefusal.NotApproved, true, true),
            new(11, 12, 13, "Bob", "", "", false, false, 14, false, OnWeb: true),
        ];
        // As IJSRuntime writes them for js/messageStore.js.
        var page = new JsonObject { ["page"] = JsonSerializer.SerializeToNode(stored, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };

        Assert.Equal(stored, MessageStoreInterop.Read(JsonRows.Of(page.ToJsonString(), MessageStoreInterop.Fields)));
        // A record of an older release has none of the later fields.
        var old = """{"page":[{"from":1,"id":2,"to":3,"fromName":"Ann","text":"hi","channel":"Ridge","isMessage":false,"out":false,"ts":4,"pending":false,"relayMs":null,"sealed":null}]}""";
        Assert.Equal([stored[0]], MessageStoreInterop.Read(JsonRows.Of(old, MessageStoreInterop.Fields)));
    }
}
