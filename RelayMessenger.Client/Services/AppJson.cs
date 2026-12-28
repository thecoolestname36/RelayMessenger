using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Direct;

namespace RelayMessenger.Client.Services;

/// <summary>
/// What the app saves on the device and reads at a start, prepared at build time: working it out by reflection took half a second of every start on a phone.
/// A type that is missing here still works, only slowly (a test names those the app uses). The nodes and the messages are read as <see cref="SavedRows"/>.
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)] // not its faster writer: that one writes a byte array that is null as ""
[JsonSerializable(typeof(MeshIdentityService.StoredIdentity))]
[JsonSerializable(typeof(NodeService.DbFile))]
[JsonSerializable(typeof(NodeService.DbNode))]
[JsonSerializable(typeof(List<NodeService.DbWaypoint>))]
[JsonSerializable(typeof(Dictionary<string, Dictionary<string, DeliveryModeService.Entry>>), TypeInfoPropertyName = "DeliveryModes")]
[JsonSerializable(typeof(DeliveryModeService.Entry), TypeInfoPropertyName = "DeliveryEntry")]
[JsonSerializable(typeof(ApprovalsClient.Saved), TypeInfoPropertyName = "SavedApprovals")]
[JsonSerializable(typeof(ApprovalsClient.Entry), TypeInfoPropertyName = "ApprovalEntry")]
[JsonSerializable(typeof(Dictionary<string, ApprovalsClient.Entry>), TypeInfoPropertyName = "ApprovalEntries")]
[JsonSerializable(typeof(MessageRouterService.SavedHeld[]))]
[JsonSerializable(typeof(List<ChannelConfig>))]
[JsonSerializable(typeof(List<SentPosition>))]
[JsonSerializable(typeof(LocationSharingService.StoredPreference))]
[JsonSerializable(typeof(List<PinEntry>))]
[JsonSerializable(typeof(MessageArchive.Meta))]
[JsonSerializable(typeof(SavedList.Saved), TypeInfoPropertyName = "SavedConversations")]
[JsonSerializable(typeof(RelayMessenger.Client.Services.Notifications.ChatEntry[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class AppJson : JsonSerializerContext
{
    /// <summary>The prepared types first; anything else by reflection.</summary>
    public static IJsonTypeInfoResolver Resolver => Made.Resolver;
    public static JsonSerializerOptions Plain => Made.Plain;

    // A class of its own: the order in which the statics of a partial class are made is not defined, and Default (in the generated part) must be there first.
    private static class Made
    {
        internal static readonly IJsonTypeInfoResolver Resolver = JsonTypeInfoResolver.Combine(Default, new DefaultJsonTypeInfoResolver());
        internal static readonly JsonSerializerOptions Plain = new() { TypeInfoResolver = Resolver };
    }
}
