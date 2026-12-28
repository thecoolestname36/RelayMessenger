using RelayMessenger.Client.Services.Mesh;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.History;

/// <summary>A channel link that gives history from <paramref name="AtUtc"/> on; <paramref name="Stamp"/> goes into the link.</summary>
public sealed record MadeHistoryLink(HistoryStamp Stamp, DateTime AtUtc);

/// <summary>
/// Makes channel links that give history (docs/history-link-plan.md): whoever opens one, however much later, is served what was sent since it
/// was made. The app says so in the channel, and the server signs the time of that word for the member who said it. The link has that stamp, and
/// is handed out only with it. Opening one is <see cref="HistorySync"/>'s.
/// </summary>
public sealed class HistoryLinks(IRelayServicesClient services, MessageRouterService router, HistorySync sync, ConversationIds ids, LocationSharingService location,
    ILogger<HistoryLinks> logger)
{
    /// <summary>How long after the channel was told the server is asked, again and again: History files what the relay passes on a moment later. Tests shorten it.</summary>
    internal TimeSpan[] Waits { get; set; } = [.. new[] { 100, 300, 600, 1_000, 1_500, 2_000 }.Select(ms => TimeSpan.FromMilliseconds(ms))];

    /// <summary>How long <see cref="IsForAsync"/> waits for a server that has not said anything yet: right after the start it is a moment. Tests shorten it.</summary>
    internal TimeSpan KnownWithin { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Whether a link to this channel gives history: the server stores it. Null while nobody has said (<see cref="HistorySync.IsStored"/>).</summary>
    public bool? IsFor(ChannelConfig channel) => sync.IsStored(ConversationKey.ForChannel(channel.Name));

    /// <summary>The same, after waiting a moment for an answer when there is none yet. Null when none came.</summary>
    public async Task<bool?> IsForAsync(ChannelConfig channel, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + KnownWithin;
        while (true)
        {
            if (IsFor(channel) is { } known) return known;
            if (DateTime.UtcNow >= until) return null;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes one. Null when the channel could not be told or the server did not sign it: such a link would give no history. Our location
    /// follows at once where the channel shares it, so that whoever joins sees us also while our app is closed.
    /// </summary>
    public async Task<MadeHistoryLink?> MakeAsync(ChannelConfig channel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var share = MeshCrypto.NewPacketId();
        // We have said nothing yet, and a server that can sign says just that. Any other answer: the channel need not hear of a link.
        if ((await AskAsync(channel, share, ct).ConfigureAwait(false)).Code != ServicesErrors.UnknownLink) return null;
        DateTime at;
        try { at = await router.TellOfLinkAsync(channel.Name, share, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "The channel could not be told of a link");
            return null;
        }
        if (await StampAsync(channel, share, ct).ConfigureAwait(false) is not { } stamp) return null;
        await location.SendLatestAsync(channel.Name, ct).ConfigureAwait(false);
        return new MadeHistoryLink(stamp, at);
    }

    private async Task<HistoryStamp?> StampAsync(ChannelConfig channel, uint share, CancellationToken ct)
    {
        foreach (var wait in Waits)
        {
            await Task.Delay(wait, ct).ConfigureAwait(false);
            var answer = await AskAsync(channel, share, ct).ConfigureAwait(false);
            if (HistoryStamp.TryParse(answer.Value?.Stamp, out var stamp) && stamp.ForAnyone) return stamp;
            logger.LogDebug("The server has no stamp for the link yet ({Status} {Code})", answer.Status, answer.Code);
        }
        return null;
    }

    private async Task<ServicesResult<HistoryLinkResponse>> AskAsync(ChannelConfig channel, uint share, CancellationToken ct)
        => ids.DirectSide(channel) is { } side && ids.ProofFor(channel, side) is { } proof
            ? await services.SendAsync<HistoryLinkResponse>(HttpMethod.Post, ServicesRoutes.HistoryLinks, new HistoryLinkRequest(proof, share), ct).ConfigureAwait(false)
            : new ServicesResult<HistoryLinkResponse>(null, 0);
}
