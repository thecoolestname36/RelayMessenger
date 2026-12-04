using RelayMessenger.Shared;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The wording and small decisions behind the history UI (storage notice, warning, errors, activity dot), kept out of the
/// Razor files so they are unit-tested.
/// </summary>
public static class HistoryNotice
{
    /// <summary>Shortest gap between two summary refreshes triggered by new DM threads.</summary>
    public static readonly TimeSpan SummaryRefreshGap = TimeSpan.FromSeconds(30);

    /// <summary>True when the relay stores this conversation's history.</summary>
    public static bool IsStored(ConversationStatus? status) => status is { Stored: true } or { Kept: true };

    /// <summary>The compact line under a thread header (and on the map).</summary>
    public static string Text(ConversationStatus? status) => status switch
    {
        { Kept: true } => "Stored on relay · kept by the relay admin",
        { Stored: true } => "Stored on relay",
        _ => "Not stored on relay",
    };

    /// <summary>
    /// What stored history means for privacy. Null when nothing is stored (nothing to warn about).
    /// A default-key channel is readable by anyone, so it gets the stronger sentence.
    /// </summary>
    public static string? Warning(ConversationStatus? status, bool defaultKey)
    {
        if (!IsStored(status)) return null;
        return KeepWarning(defaultKey);
    }

    /// <summary>True for a PSK that decodes to one byte (the well-known default keys, as in Meshtastic's "AQ==").</summary>
    public static bool IsDefaultKey(string? psk)
    {
        if (string.IsNullOrWhiteSpace(psk)) return false;
        try { return Convert.FromBase64String(psk.Trim()).Length == 1; }
        catch (FormatException) { return false; }
    }

    /// <summary>Unobtrusive text for a failed fetch, or null for success (and for cases with nothing to retry: no id yet, cancelled, a relay without history, offline: the Connection tab says so and the reconnect loads it again).</summary>
    public static string? ErrorText(HistoryFetchResult? result)
        => result is null or { Ok: true } or { Error: "no-conversation" or "cancelled" or "unknown-op" or "not-connected" } ? null : $"Couldn't load history ({Describe(result.Error)}). Tap to retry.";

    /// <summary>Short reason for an error code.</summary>
    public static string Describe(string? error) => error switch
    {
        "timeout" => "timeout",
        "not-connected" => "not connected",
        "busy" => "relay busy",
        "forbidden" => "not allowed",
        "no-conversation" => "unknown conversation",
        null or "" => "unknown error",
        _ => error,
    };

    /// <summary>The activity dot shows only when there is no unread badge (one signal per row).</summary>
    public static bool ShowActivityDot(bool hasActivity, int unread) => hasActivity && unread == 0;

    /// <summary>Whether a new DM thread should trigger a summary refresh now (at most once per <see cref="SummaryRefreshGap"/>).</summary>
    public static bool ShouldRefreshSummary(DateTime? lastRefreshUtc, DateTime nowUtc)
        => lastRefreshUtc is not { } last || nowUtc - last >= SummaryRefreshGap;

    /// <summary>"Relay access" line.</summary>
    public static string AccessText(string access) => access switch
    {
        RelayAccess.Admin => "Admin",
        RelayAccess.Approved => "Approved",
        _ => "Anonymous",
    };

    // ---- The "Keep history" toggle (docs/history-plan.md §6) ----

    /// <summary>What turning the toggle on does for this user.</summary>
    public enum ToggleAction
    {
        /// <summary>Nothing (disabled, or already waiting).</summary>
        None,
        /// <summary><c>lease.add</c>: approved users and admins keep it themselves.</summary>
        Lease,
        /// <summary><c>access.request</c>: anonymous users ask the admin.</summary>
        Request,
    }

    /// <summary>The toggle's look: its caption, position, whether it can be flipped, and what flipping on does.</summary>
    public sealed record ToggleState(string Text, bool On, bool Enabled, ToggleAction TurnOn);

    /// <summary>The state table of §6, from the relay's status for this conversation and my access.</summary>
    public static ToggleState Toggle(ConversationStatus? status, string access)
    {
        var on = access is RelayAccess.Approved or RelayAccess.Admin ? ToggleAction.Lease : ToggleAction.Request;
        return status switch
        {
            { Kept: true } => new("Stored · kept by the relay admin", true, false, ToggleAction.None),
            { Mine: true } => new("Stored", true, true, ToggleAction.None),
            { Request: RelayRequestStates.Pending } => new("Waiting for relay admin approval", true, false, ToggleAction.None),
            { Request: RelayRequestStates.Denied } => new("Not approved by the relay admin. Turn on to ask again", false, true, ToggleAction.Request),
            { Stored: true } => new("Stored · by another user", false, true, on),
            _ => new("Not stored on the relay", false, true, on),
        };
    }

    /// <summary>The privacy warning shown before keeping history. A default-key channel is readable by anyone, so it says so.</summary>
    public static string KeepWarning(bool defaultKey) => defaultKey
        ? "Anyone can read this channel's history: it uses the public default key."
        : "Anyone who knows this conversation can download its history from the relay. Messages stay encrypted, but who sent them and when is visible.";

    /// <summary>Text for the confirm step of turning the toggle on.</summary>
    public static string KeepPrompt(ToggleAction action, bool defaultKey)
        => (action == ToggleAction.Request ? "This sends a request to the relay admin, who decides whether to keep it. " : "")
            + KeepWarning(defaultKey);

    /// <summary>A specific reason for a failed lease, request or admin call.</summary>
    public static string ErrorMessage(string? error) => error switch
    {
        RelayErrors.Forbidden => "The relay refused: you are not approved for this. Ask the relay admin.",
        RelayErrors.Busy => "The relay is busy or its list is full. Try again later.",
        RelayErrors.BadRequest => "The relay didn't understand that request.",
        RelayErrors.Unknown => "This relay doesn't support that yet.",
        "timeout" => "The relay didn't answer in time.",
        "not-connected" => "Not connected to the relay.",
        "no-conversation" => "This conversation has no relay id yet.",
        "cancelled" => "Cancelled.",
        null or "" => "Unknown error.",
        _ => $"The relay said: {error}.",
    };

    // ---- Key check for access requests (§9) ----

    /// <summary>Outcome of comparing a request's key with the key this device has for that node.</summary>
    public enum KeyMatch { Matches, Different, NoRecord }

    /// <summary>The last six characters of a base64 public key: short enough to read out over the phone.</summary>
    public static string Fingerprint(string? keyBase64)
    {
        var k = (keyBase64 ?? "").TrimEnd('=');
        return k.Length <= 6 ? k : k[^6..];
    }

    /// <summary>Compares the requested key (base64) with the key on record for the node.</summary>
    public static KeyMatch CheckKey(string? requestKeyBase64, byte[]? knownKey)
    {
        if (knownKey is not { Length: > 0 }) return KeyMatch.NoRecord;
        try
        {
            return Convert.FromBase64String(requestKeyBase64 ?? "").AsSpan().SequenceEqual(knownKey) ? KeyMatch.Matches : KeyMatch.Different;
        }
        catch (FormatException) { return KeyMatch.Different; }
    }

    /// <summary>The line under a request: whether its key is the one this device has for that person.</summary>
    public static string KeyCheckText(KeyMatch match, string name) => match switch
    {
        KeyMatch.Matches => $"✓ Matches the key you have for {name}",
        KeyMatch.Different => $"⚠ Different key from the one you have for {name}",
        _ => "No key on record — confirm the last characters with them",
    };

    /// <summary>A conversation id as people read it: the channel name, or a DM with node ids.</summary>
    public static string ConversationLabel(string conversation, Func<uint, string>? nodeName = null)
    {
        if (!ConversationId.TryParse(conversation, out var id)) return conversation;
        if (!id.IsDirect) return id.ChannelName!;
        nodeName ??= n => $"!{n:x8}";
        return $"DM {nodeName(id.NodeA)} / {nodeName(id.NodeB)}";
    }
}
