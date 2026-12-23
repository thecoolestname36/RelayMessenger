using System.Text;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Shared.UnitTests;

/// <summary>The Relay Services contract: JSON, routes, hub names, mesh envelope headers.</summary>
public class ServicesWireTests
{
    [Fact]
    public void Records_RoundTripAsCamelCaseJson_WithoutNulls()
    {
        var page = new HistoryPageResponse([new HistoryPacket("msh/US/2/e/LongFast/!0000000a", [1, 2, 3], 42)], More: true, AsOfMs: 7);
        var json = Encoding.UTF8.GetString(ServicesJson.Serialize(page));
        Assert.Contains("\"relayTimeMs\":42", json);
        Assert.Contains("\"payload\":\"AQID\"", json); // bytes as base64
        var back = ServicesJson.Deserialize<HistoryPageResponse>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal(page.Packets[0].Payload, back.Packets[0].Payload);
        Assert.True(back.More);

        var me = Encoding.UTF8.GetString(ServicesJson.Serialize(new AccessMeResponse(ServicesAccess.Anonymous)));
        Assert.Equal("{\"access\":\"anonymous\"}", me);

        var certificate = Convert.ToBase64String(new byte[ChannelSignature.Length]);
        var registration = new PushRegistration("https://fcm.googleapis.com/x", "p", "a",
            [new ConversationProof("ch:8:" + new string('a', 64) + ":Chat", certificate)], true, [new string('b', 64)]);
        var regJson = Encoding.UTF8.GetString(ServicesJson.Serialize(registration));
        Assert.Contains("\"channels\":[{\"id\":\"ch:8:", regJson);
        Assert.Contains("\"proof\":\"" + certificate + "\"", regJson);
        Assert.DoesNotContain("challenge", regJson, StringComparison.OrdinalIgnoreCase);
        var regBack = ServicesJson.Deserialize<PushRegistration>(ServicesJson.Serialize(registration))!;
        Assert.Equal(registration.Channels, regBack.Channels);
        Assert.Equal(new[] { new string('b', 64) }, regBack.MutedDirects!);

        var dm = Encoding.UTF8.GetString(ServicesJson.Serialize(new ConversationProof("dm:x:y")));
        Assert.Equal("{\"id\":\"dm:x:y\"}", dm); // a DM carries no certificate
    }

    [Fact]
    public void Deserialize_NeverThrows() => Assert.Null(ServicesJson.Deserialize<TokenRequest>("{nope"u8));

    [Fact]
    public void EveryRequestRecord_HasDataAnnotationsOnItsConstructorParameters()
    {
        // MVC validates positional records through their constructor parameters (attributes on properties are refused).
        foreach (var type in new[] { typeof(TokenRequest), typeof(ApprovalRequestBody), typeof(ApprovalStatusRequest), typeof(ApprovalBody), typeof(HistorySyncRequest),
                     typeof(HistoryStatusRequest), typeof(HistoryPageRequest), typeof(PageConversation), 
                     typeof(PushRegistration),
                     typeof(PushUnregisterBody), typeof(ConversationProof) })
        {
            var parameters = type.GetConstructors().Single().GetParameters();
            Assert.Contains(parameters, p => p.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), false).Length > 0);
            foreach (var property in type.GetProperties())
                Assert.Empty(property.GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.ValidationAttribute), false));
        }
    }

    [Fact]
    public void Approvals_AsJson()
    {
        static string Json<T>(T value) => Encoding.UTF8.GetString(ServicesJson.Serialize(value));
        var request = new ApprovalRequestBody(ApprovalKinds.Broadcast, [new("dc:x", "p"), new("ch:y")], "Ann", 0);
        Assert.Equal("{\"what\":\"broadcast\",\"conversations\":[{\"id\":\"dc:x\",\"proof\":\"p\"},{\"id\":\"ch:y\"}],\"label\":\"Ann\",\"number\":0}", Json(request)); // number 0 is a number
        Assert.Equal(0, ServicesJson.Deserialize<ApprovalRequestBody>(ServicesJson.Serialize(request))!.Number);
        Assert.Equal("{\"what\":\"broadcast\",\"conversations\":[{\"id\":\"dm:x\"}],\"peerNode\":\"!00002601\"}", Json(new ApprovalRequestBody(ApprovalKinds.Broadcast, [new("dm:x")], PeerNode: "!00002601")));
        Assert.Equal("{\"conversation\":\"dm:x\",\"state\":\"approved\",\"byMe\":false,\"peerNode\":\"!00002601\"}", Json(new ApprovalStatus("dm:x", ApprovalStates.Approved, PeerNode: "!00002601")));
        Assert.Equal("{\"what\":\"history\",\"conversations\":[]}", Json(new ApprovalStatusRequest(ApprovalKinds.History, [])));
        Assert.Equal("{\"conversation\":\"dc:x\",\"state\":\"approved\",\"number\":3,\"byMe\":false}", Json(new ApprovalStatus("dc:x", ApprovalStates.Approved, 3)));
        Assert.Equal("{\"what\":\"broadcast\",\"conversation\":\"dc:x\",\"state\":\"none\"}", Json(new ApprovalNews(ApprovalKinds.Broadcast, "dc:x", ApprovalStates.None)));
        Assert.Equal("{\"what\":\"history\",\"conversation\":\"dc:x\"}", Json(new ApprovalBody(ApprovalKinds.History, "dc:x")));
        Assert.Equal("{\"what\":\"history\",\"conversation\":\"dc:x\",\"atMs\":7}", Json(new ApprovalBody(ApprovalKinds.History, "dc:x", 7)));
        Assert.All(ApprovalKinds.All, what => Assert.True(ApprovalKinds.IsKnown(what)));
        Assert.False(ApprovalKinds.IsKnown("Broadcast"));
        Assert.False(ApprovalKinds.IsKnown(null));
    }

    [Fact]
    public void TheRelaysQuestion_AsJson()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        Assert.Equal("{\"channel\":\"Hikers\",\"hash\":113,\"id\":5}", System.Text.Json.JsonSerializer.Serialize(new BroadcastQuestion("Hikers", 113, Id: 5), web));
        Assert.Equal("{\"from\":\"07a3\",\"to\":\"!00002601\",\"id\":6}", System.Text.Json.JsonSerializer.Serialize(new BroadcastQuestion(From: "07a3", To: "!00002601", Id: 6), web));
        Assert.Equal(new BroadcastAnswer(true, 6), System.Text.Json.JsonSerializer.Deserialize<BroadcastAnswer>("{\"allowed\":true,\"id\":6}", web));
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<BroadcastAnswer>("{}", web)!.Allowed); // says nothing: no answer
        Assert.Equal("/approval", BroadcastCheck.Route); // on the relay, beside /msh: apart from MQTT
    }

    [Fact]
    public void Routes_AreUnderApiV1_ExceptHealth()
    {
        foreach (var field in typeof(ServicesRoutes).GetFields().Where(f => f.IsLiteral && f.Name is not ("Base" or "HealthLive" or "HealthReady")))
            Assert.StartsWith("/api/v1/", (string)field.GetValue(null)!);
        Assert.Equal("/api/v1/hub", ServicesHub.Path);
    }

    [Fact]
    public void TheBodyLimit_TakesTwoHundredConversationsWithCertificates()
    {
        var keyId = new string('c', ChannelKeyId.Length);
        var certificate = Convert.ToBase64String(new byte[ChannelSignature.Length]);
        var entries = Enumerable.Range(0, ServicesLimits.MaxConversations)
            .Select(i => new PageConversation($"ch:255:{keyId}:{new string('n', 29)}{i:000}", long.MaxValue, certificate)).ToArray();
        var body = ServicesJson.Serialize(new HistoryPageRequest(entries, long.MaxValue, long.MaxValue, ServicesLimits.MaxPageLimit));
        Assert.InRange(body.Length, 32 * 1024 + 1, ServicesLimits.MaxBodyBytes);
    }

    [Fact]
    public void HubGroups_AreByKeyAndConversation()
    {
        Assert.Equal("key:abc=", ServicesHub.KeyGroup("abc="));
        Assert.Equal("conv:ch:8:x", ServicesHub.ConversationGroup("ch:8:x"));
        Assert.NotEqual(ServicesHub.AdminsGroup, ServicesHub.KeyGroup("admins"));
    }
}

public class MeshEnvelopeHeaderTests
{
    // Hand-encoded protobuf: ServiceEnvelope { packet (1), channel_id (2) }, MeshPacket { from (1, fixed32), to (2, fixed32),
    // channel (3, varint), decoded (4) | encrypted (5), id (6, fixed32) }.
    private static byte[] Envelope(uint from, uint to, byte channel, bool encrypted, uint id, string channelId)
    {
        var packet = new List<byte>();
        packet.Add(0x0d); packet.AddRange(BitConverter.GetBytes(from));
        packet.Add(0x15); packet.AddRange(BitConverter.GetBytes(to));
        packet.Add(0x18); packet.Add(channel);
        packet.Add((byte)(encrypted ? 0x2a : 0x22)); packet.Add(2); packet.Add(0x08); packet.Add(0x01);
        packet.Add(0x35); packet.AddRange(BitConverter.GetBytes(id));
        var name = Encoding.UTF8.GetBytes(channelId);
        var envelope = new List<byte> { 0x0a, (byte)packet.Count };
        envelope.AddRange(packet);
        envelope.Add(0x12); envelope.Add((byte)name.Length); envelope.AddRange(name);
        return [.. envelope];
    }

    [Fact]
    public void ReadsEncryptedChannelPacket()
    {
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/LongFast/!0000000a", Envelope(10, 0xFFFFFFFF, 8, true, 77, "LongFast"), out var h));
        Assert.Equal(ConversationId.Channel("LongFast", 8), h.Conversation);
        Assert.Equal((10u, 0xFFFFFFFFu, 77u), (h.From, h.To, h.Id));
        Assert.True(h.Encrypted);
    }

    [Fact]
    public void DecodedPacket_IsNotEncrypted()
    {
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/LongFast/!0000000a", Envelope(10, 0xFFFFFFFF, 0, false, 77, "LongFast"), out var h));
        Assert.False(h.Encrypted);
    }

    [Fact]
    public void PkiPacket_IsADirectConversation()
    {
        var payload = Envelope(10, 11, 0, true, 5, "PKI");
        Assert.True(MeshEnvelope.TryReadHeader("msh/US/2/e/PKI/!0000000a", payload, out var h));
        Assert.Equal(ConversationId.Direct(10, 11), h.Conversation);
        Assert.Equal((10u, 11u, 5u), (h.From, h.To, h.Id));
    }

    [Fact]
    public void Garbage_IsRefused() => Assert.False(MeshEnvelope.TryReadHeader("msh/US/2/e/x/!1", [0xff, 0xff], out _));
}
