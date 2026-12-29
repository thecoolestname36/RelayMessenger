using Microsoft.Extensions.Logging;
using RelayMessenger.Server.Services.Common.Hub;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.History.Services;

/// <summary>Tells the hub that what is stored changed.</summary>
internal static class HubNudges
{
    /// <summary>
    /// What is stored of these conversations was deleted: a nudge for each, never for a packet, and never with a request's token. A
    /// failing hub never fails the change.
    /// </summary>
    public static async Task TellAsync(this IHubNotifier hub, IEnumerable<KeyedConversationId> conversations, ILogger logger)
    {
        foreach (var conversation in conversations)
        {
            try { await hub.StatusChangedAsync(conversation, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not announce a status change of {Conversation}.", conversation); }
        }
    }
}
