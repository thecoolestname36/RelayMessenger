using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>A channel link that gives history from <paramref name="AtUtc"/> on; <paramref name="Key"/> goes into the link.</summary>
public sealed record MadeHistoryLink(HistoryLinkKey Key, DateTime AtUtc);

/// <summary>
/// Makes channel links that give history (docs/history-link-plan.md): whoever opens one, however much later, is served what was sent since it
/// was made. The app says so in the channel, which is the server's stamp, and hands the link out only once the server has confirmed it.
/// Using one is <see cref="HistorySync"/>'s.
/// </summary>
public sealed class HistoryLinks(IRelayServicesClient services, MessageRouterService router, HistorySync sync, LocationSharingService location, ILogger<HistoryLinks> logger)
{
    /// <summary>How long after the channel was told the server is asked, again and again: History files what the relay passes on a moment later. Tests shorten it.</summary>
    internal TimeSpan[] Waits { get; set; } = [.. new[] { 100, 300, 600, 1_000, 1_500, 2_000 }.Select(ms => TimeSpan.FromMilliseconds(ms))];

    /// <summary>A link to this channel gives history: the server stores it.</summary>
    public bool IsFor(ChannelConfig channel) => services.IsAvailable && HistoryNotice.IsStored(sync.GetStatus(ConversationKey.ForChannel(channel.Name)));

    /// <summary>
    /// Makes one. Null when the channel could not be told or the server did not confirm it: such a link would give no history. Our location
    /// follows at once where the channel shares it, so that whoever joins sees us also while our app is closed.
    /// </summary>
    public async Task<MadeHistoryLink?> MakeAsync(ChannelConfig channel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var key = HistoryLinkKey.New();
        // Nobody made this link yet, and a server that can take one says just that. Any other answer: the channel need not hear of it.
        if ((await sync.UseLinkAsync(channel, key, ct).ConfigureAwait(false)).Code != ServicesErrors.UnknownLink) return null;
        DateTime at;
        try { at = await router.TellOfLinkAsync(channel.Name, key.Id, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "The channel could not be told of a link");
            return null;
        }
        if (!await IsConfirmedAsync(channel, key, ct).ConfigureAwait(false)) return null;
        await location.SendLatestAsync(channel.Name, ct).ConfigureAwait(false);
        return new MadeHistoryLink(key, at);
    }

    // The question is the one whoever joins asks, so a yes says that the link works.
    private async Task<bool> IsConfirmedAsync(ChannelConfig channel, HistoryLinkKey key, CancellationToken ct)
    {
        foreach (var wait in Waits)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            var answer = await sync.UseLinkAsync(channel, key, ct).ConfigureAwait(false);
            if (answer.Ok) return true;
            logger.LogDebug("The server does not know the link yet ({Status} {Code})", answer.Status, answer.Code);
        }
        return false;
    }
}
