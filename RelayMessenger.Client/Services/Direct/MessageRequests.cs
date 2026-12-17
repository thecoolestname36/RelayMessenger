namespace RelayMessenger.Client.Services.Direct;

/// <summary>What a direct text from someone means for the conversation with them.</summary>
public enum TextStanding
{
    /// <summary>No request: the user wrote first, opened their link, the text carries this device's token, or the conversation exists.</summary>
    NoRequest,
    /// <summary>A first text from someone new: a request starts.</summary>
    StartsRequest,
    /// <summary>One already waits for this sender: the text joins it.</summary>
    JoinsRequest,
    /// <summary>The user's own text to a person whose request waits: the user wrote, so it is a DM now.</summary>
    EndsRequest,
}

/// <param name="ConversationExists">An approved DM with the sender exists.</param>
/// <param name="UserWroteFirst">The user wrote to them, from this or another device.</param>
/// <param name="LinkOpened">The user opened their link.</param>
/// <param name="CarriesToken">The text's <c>invite</c> is this device's token.</param>
/// <param name="RequestWaiting">A request from this sender waits.</param>
/// <param name="OwnText">The text is the user's own (this or another device).</param>
public readonly record struct RequestInput(bool ConversationExists, bool UserWroteFirst, bool LinkOpened, bool CarriesToken, bool RequestWaiting, bool OwnText = false);

/// <summary>A text a request holds. Equal relay times keep list order (later = newer).</summary>
public readonly record struct HeldText(uint From, uint PacketId, long RelayMs);

/// <summary>A request that waits: <paramref name="StartedMs"/> is the relay time at which it began to wait.</summary>
public readonly record struct WaitingRequest(uint Peer, long StartedMs);

/// <summary>What Approve changes. <paramref name="SeenFromMs"/>: the person is seen on the web app from this relay time, the
/// earliest Direct text held (null: none held). <paramref name="OwesEmptyMode"/>: send one empty <c>mode</c>.</summary>
public readonly record struct Approval(long? SeenFromMs, bool OwesEmptyMode);

/// <summary>A held text for <see cref="MessageRequests.Approve"/>: its path, its relay time, and whether it is the other person's.</summary>
public readonly record struct ApprovedText(ArrivalPath Path, long RelayMs, bool FromPeer = true);

/// <summary>
/// The rules of "a first message from someone new is a request" (docs/direct-delivery-plan.md, Requests), pure. The caps
/// are callable on their own: the caller applies them only when no history stream runs, as today's held DMs are.
/// </summary>
public static class MessageRequests
{
    public const int MaxTextsPerRequest = 20;
    public const int MaxRequests = 50;

    public static TextStanding Classify(RequestInput i)
    {
        if (i.RequestWaiting) return i.OwnText ? TextStanding.EndsRequest : TextStanding.JoinsRequest;
        if (i.OwnText || i.ConversationExists || i.UserWroteFirst || i.LinkOpened || i.CarriesToken) return TextStanding.NoRequest;
        return TextStanding.StartsRequest;
    }

    /// <summary>The texts to cut from a request so that its newest <see cref="MaxTextsPerRequest"/> stay.</summary>
    public static IReadOnlyList<HeldText> TextsToCut(IReadOnlyList<HeldText> held)
    {
        ArgumentNullException.ThrowIfNull(held);
        if (held.Count <= MaxTextsPerRequest) return [];
        return held.Select((t, index) => (t, index))
            .OrderBy(x => x.t.RelayMs).ThenBy(x => x.index)
            .Take(held.Count - MaxTextsPerRequest)
            .Select(x => x.t).ToList();
    }

    /// <summary>The requests that give way (the oldest first) so that at most <see cref="MaxRequests"/> wait; the same as Deny for each.</summary>
    public static IReadOnlyList<uint> RequestsToDrop(IReadOnlyList<WaitingRequest> waiting)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        if (waiting.Count <= MaxRequests) return [];
        return waiting.Select((r, index) => (r, index))
            .OrderBy(x => x.r.StartedMs).ThenBy(x => x.index)
            .Take(waiting.Count - MaxRequests)
            .Select(x => x.r.Peer).ToList();
    }

    /// <summary>
    /// What Approve changes. The person is seen from the earliest <c>web/</c> text of theirs it holds. An empty <c>mode</c> is
    /// owed when the DM is Direct after that (seen, and not turned off) and the request holds Broadcast texts of theirs: those
    /// are shown, and their app has to learn that this one is Direct.
    /// </summary>
    public static Approval Approve(IReadOnlyList<ApprovedText> held, bool seenBefore, bool off)
    {
        ArgumentNullException.ThrowIfNull(held);
        var web = held.Where(t => t.FromPeer && t.Path == ArrivalPath.Web).Select(t => (long?)t.RelayMs).Min();
        var direct = (seenBefore || web is not null) && !off;
        return new Approval(web, direct && held.Any(t => t.FromPeer && t.Path == ArrivalPath.Mesh));
    }
}
