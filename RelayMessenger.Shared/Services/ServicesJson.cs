using System.Text.Json;
using System.Text.Json.Serialization;

namespace RelayMessenger.Shared.Services;

/// <summary>
/// The one JSON shape of the Relay Services contract (camelCase, nulls left out), source-generated so the trimmed web client
/// never loses a property. Services add <see cref="ServicesJsonContext.Default"/> to their resolver chain; the client
/// serializes with <see cref="Options"/>.
/// </summary>
public static class ServicesJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = ServicesJsonContext.Default,
    };

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    /// <summary>Parses JSON; null for malformed input or a missing required field (never throws).</summary>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(utf8, Options); }
        catch (JsonException) { return null; }
        catch (NotSupportedException) { return null; }
    }
}

/// <summary>Compile-time JSON metadata for every Relay Services record.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ConversationProof))]
[JsonSerializable(typeof(ConversationProof[]))]
[JsonSerializable(typeof(ChallengeResponse))]
[JsonSerializable(typeof(TokenRequest))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSerializable(typeof(AccessMeResponse))]
[JsonSerializable(typeof(AccessRequestBody))]
[JsonSerializable(typeof(AdminKeyBody))]
[JsonSerializable(typeof(AccessAdminOverview))]
[JsonSerializable(typeof(CountResponse))]
[JsonSerializable(typeof(HistorySyncRequest))]
[JsonSerializable(typeof(HistorySyncResponse))]
[JsonSerializable(typeof(HistoryStatus))]
[JsonSerializable(typeof(HistoryStatusRequest))]
[JsonSerializable(typeof(HistoryStatusResponse))]
[JsonSerializable(typeof(HistoryPageRequest))]
[JsonSerializable(typeof(HistoryCursorsRequest))]
[JsonSerializable(typeof(HistoryPageResponse))]
[JsonSerializable(typeof(LeaseBody))]
[JsonSerializable(typeof(LeaseListResponse))]
[JsonSerializable(typeof(HistoryAdminOverview))]
[JsonSerializable(typeof(AdminConversationBody))]
[JsonSerializable(typeof(AdminPurgeBody))]
[JsonSerializable(typeof(AdminClearLeaseBody))]
[JsonSerializable(typeof(AdminKeepBody))]
[JsonSerializable(typeof(VapidResponse))]
[JsonSerializable(typeof(PushRegistration))]
[JsonSerializable(typeof(PushUnregisterBody))]
[JsonSerializable(typeof(PushCheckBody))]
[JsonSerializable(typeof(PushStatesResponse))]
[JsonSerializable(typeof(PushAdminOverview))]
[JsonSerializable(typeof(PushAlert))]
[JsonSerializable(typeof(WebText))]
[JsonSerializable(typeof(WebMode))]
[JsonSerializable(typeof(WebAck))]
[JsonSerializable(typeof(WebReaction))]
[JsonSerializable(typeof(string[]))]
public sealed partial class ServicesJsonContext : JsonSerializerContext;
