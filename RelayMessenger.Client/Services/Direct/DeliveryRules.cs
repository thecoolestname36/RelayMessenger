namespace RelayMessenger.Client.Services.Direct;

/// <summary>What arrived.</summary>
public enum ArrivalKind { Text, Mode }

/// <summary>Which topic family carried it: <c>web/</c> or <c>msh/</c> (a <c>mode</c> only ever comes on <c>web/</c>).</summary>
public enum ArrivalPath { Web, Mesh }

/// <summary>Who sent it: the other person, or another device of the user (the same key).</summary>
public enum ArrivalFrom { Peer, OwnDevice }

/// <summary>
/// One arrival, live or from history (the table is the same). <paramref name="WebProven"/>: a live <c>msh/</c> packet whose
/// <c>relay-src</c> is <c>web-proven</c> with a <c>relay-key</c> equal to the key on record, i.e. it shows the sender's web app.
/// <paramref name="Id"/> is the text's packet id.
/// </summary>
public readonly record struct Arrival(ArrivalKind Kind, ArrivalPath Path, long RelayMs, ArrivalFrom From, uint Id, bool WebProven = false);

/// <summary>Whether this device has a conversation with the person: none yet, a request that waits, or an approved DM.</summary>
public enum Standing { Unknown, Waiting, Approved }

/// <summary>The DM's state: <paramref name="SinceMs"/> is <see cref="DeliveryModeService.SinceMs"/> (null when not seen).</summary>
public readonly record struct DmState(bool Seen, bool Off, long? SinceMs, Standing Standing)
{
    public bool IsDirect => Seen && !Off;
}

/// <summary>A <c>mode</c> this app owes: its <paramref name="IgnoredId"/> is the id of the text it reports, or null for an empty one.</summary>
public readonly record struct OwedMode(uint? IgnoredId);

/// <summary>
/// What to do with an arrival. <paramref name="Show"/>: show it (a text) or take it in (a <c>mode</c>); false = ignore it, nothing
/// says so. <paramref name="NowSeen"/>: the person is now seen on the web app, from the arrival's relay time (the caller notes
/// it, earliest wins). <paramref name="Owed"/>: a <c>mode</c> to send, if any. <paramref name="Marks"/>: the ids in this
/// <c>mode</c> mark our Broadcast texts "Not received".
/// </summary>
public readonly record struct DeliveryDecision(bool Show, bool NowSeen, OwedMode? Owed, bool Marks)
{
    public static readonly DeliveryDecision Ignored = new(false, false, null, false);
}

/// <summary>
/// The receiving table of docs/direct-delivery-plan.md as one pure function: no state, no clock, no I/O.
/// </summary>
public static class DeliveryRules
{
    /// <summary>A text older than this is not reported as ignored (history may bring old ones).</summary>
    public static readonly TimeSpan ReportWindow = TimeSpan.FromDays(7);

    /// <param name="nowMs">The relay's current time, for the report window.</param>
    public static DeliveryDecision Decide(Arrival a, DmState dm, long nowMs)
    {
        // A request that waits answers nothing and the table does not apply: its texts are held and shown, and a mode from a key
        // without an approved conversation is dropped. Nothing about the person is learned until Approve.
        if (dm.Standing != Standing.Approved)
        {
            return a.Kind == ArrivalKind.Text ? new DeliveryDecision(true, false, null, false) : DeliveryDecision.Ignored;
        }

        var peer = a.From == ArrivalFrom.Peer;
        if (a.Kind == ArrivalKind.Mode)
        {
            // From an own device it lists the other person's texts, so it marks nothing; it is still a Direct message in this
            // conversation, so their web app is seen.
            return new DeliveryDecision(true, !dm.Seen, null, peer);
        }

        if (a.Path == ArrivalPath.Web)
            return new DeliveryDecision(true, !dm.Seen, null, false);

        // A text on msh/.
        if (dm.IsDirect && a.RelayMs > dm.SinceMs)
        {
            // Only the other person is answered, and only for a text that is not old: an own device's ignored Broadcast is not.
            OwedMode? owed = peer && nowMs - a.RelayMs <= ReportWindow.TotalMilliseconds ? new OwedMode(a.Id) : null;
            return new DeliveryDecision(false, false, owed, false);
        }

        // Shown as today. The packet that shows their web app is at SinceMs itself: shown, and their next one is Direct and
        // owes them one empty mode, unless the user turned Direct off.
        var shows = peer && a.WebProven && !dm.Seen;
        return new DeliveryDecision(true, shows, shows && !dm.Off ? new OwedMode(null) : null, false);
    }
}
