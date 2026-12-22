using RelayMessenger.Client.Services.History;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The wording and small decisions behind the history UI (storage notice, warning, errors, the thread's top), kept out of the
/// Razor files so they are unit-tested.
/// </summary>
public static class HistoryNotice
{
    /// <summary>True when the relay stores this conversation's history.</summary>
    public static bool IsStored(ConversationStatus? status) => status is { Stored: true } or { Kept: true };

    /// <summary>
    /// What stored history means for privacy. Null when nothing is stored (nothing to warn about).
    /// A default-key channel is readable by anyone, so it gets the stronger sentence.
    /// </summary>
    public static string? Warning(ConversationStatus? status, bool defaultKey)
    {
        if (!IsStored(status)) return null;
        return KeepWarning(defaultKey);
    }

    /// <summary>True for one of the well-known default keys (as Meshtastic's "AQ==").</summary>
    public static bool IsDefaultKey(string? psk) => ChannelKey.KindOf(psk) == ChannelKeyKind.Public;

    /// <summary>Short reason for an error code.</summary>
    public static string Describe(string? error) => error switch
    {
        RelayHistoryService.Unreachable => "no answer",
        RelayHistoryService.NotOffered => "history is off there",
        ServicesErrors.NotReady => "server starting",
        ServicesErrors.Busy => "server busy",
        ServicesErrors.Forbidden => "not allowed",
        null or "" => "unknown error",
        _ => error,
    };

    // ---- The thread's top (docs/history-sync-plan.md §6) ----

    /// <summary>The quiet row at the top of a thread while a stream still has older messages to bring.</summary>
    public const string LoadingEarlierText = "Loading earlier messages…";

    /// <summary>Whether the thread shows <see cref="LoadingEarlierText"/>: this device loads the conversation and a hole of it is still open.</summary>
    public static bool ShowLoadingEarlier(bool loads, bool hasHole) => loads && hasHole;

    /// <summary>
    /// Relay time (Unix ms) to stream a conversation below when its thread is scrolled to the top: the lowest relay time
    /// among the messages the device holds, since the archive trims by relay time. Null when there is nothing to ask: the
    /// device does not load the conversation, it was asked already in this page load, no message has a relay time, or the
    /// archive never trimmed it (<see cref="MessageArchive.WasTrimmed"/>): then the device already has everything the relay
    /// sent, and asking would only stream it again.
    /// </summary>
    public static long? StreamBelowFrom(IReadOnlyList<ChatMessage> messages, bool loads, bool alreadyAsked, bool trimmed)
        => !loads || alreadyAsked || !trimmed ? null : messages.Min(m => m.RelayMs);

    /// <summary>
    /// Messages a thread draws at first, and how many more each time its top is reached. Memory may hold far more, and
    /// drawing thousands of bubbles on every refresh would lock the page.
    /// </summary>
    public const int ThreadPage = 500;

    /// <summary>The newest <paramref name="count"/> messages, newest first (the order the column-reverse list wants).</summary>
    public static IEnumerable<ChatMessage> NewestFirst(IReadOnlyList<ChatMessage> messagesOldestFirst, int count)
    {
        for (var i = messagesOldestFirst.Count - 1; i >= 0 && count > 0; i--, count--) yield return messagesOldestFirst[i];
    }

    /// <summary>"Relay access" line.</summary>
    public static string AccessText(string access) => access switch
    {
        ServicesAccess.Admin => "Admin",
        ServicesAccess.Approved => "Approved",
        _ => "Anonymous",
    };

    // ---- The load switch and the keeper button (docs/history-switch-plan.md) ----

    /// <summary>Shown in the confirm step when tapping a keep (green bookmark) the admin does not also hold.</summary>
    public const string ReleasePrompt = "If no one else keeps it, the history is deleted.";

    /// <summary>A DM's <see cref="ReleasePrompt"/>.</summary>
    public const string DirectReleasePrompt = "If the other person does not keep it either, messages still waiting on the server are deleted.";

    /// <summary>The confirm step's release text for a channel or a DM.</summary>
    public static string ReleasePromptFor(bool direct) => direct ? DirectReleasePrompt : ReleasePrompt;

    /// <summary>The keeper row's note under "Keeper": the button's own note, else what its state means for a channel or a DM.</summary>
    public static string KeeperNote(KeeperState keeper, bool direct) => keeper.Note ?? keeper.Look switch
    {
        KeeperLook.Keeper => direct ? "The server holds messages for offline users" : "You keep this history on the server",
        KeeperLook.Waiting => "Waiting for approval",
        KeeperLook.Offline => "Offline",
        _ => direct ? "Ask the server to hold messages for offline users" : "Ask the server to store this history",
    };

    /// <summary>Said before a remove, rename or key change releases your keep (editor, Remove confirm, invite dialog).</summary>
    public const string ChangeReleaseWarning = "Your keep on the server is released; if no one else keeps it, its history is deleted.";

    /// <summary>The History section's disabled caption while the relay cannot yet identify the channel (new, or name or key edited).</summary>
    public const string SaveFirstText = "Save the channel to change history settings";

    /// <summary>The load switch's look: bright green on, muted green off, grey and disabled when there is nothing to load.</summary>
    public enum LoadLook { On, Off, Disabled }

    /// <summary>The load switch: look, position, whether it can be tapped, and its accessible label.</summary>
    public sealed record LoadSwitchState(LoadLook Look, bool On, bool Enabled, string Text);

    /// <summary>
    /// The load switch from the relay's status and this device's saved choice. A disabled switch is shown off but keeps the
    /// saved choice: this never says "off" for anything but the user's own tap.
    /// </summary>
    public static LoadSwitchState LoadSwitch(ConversationStatus? status, bool loading)
    {
        if (!IsStored(status))
            return new(LoadLook.Disabled, false, false, status is null ? "Load history: unknown (offline)" : "Load history: not stored on the server");
        return loading
            ? new(LoadLook.On, true, true, "Load history: on")
            : new(LoadLook.Off, false, true, "Load history: off");
    }

    /// <summary>The keeper button's look.</summary>
    public enum KeeperLook { NotKeeper, Waiting, Offline, Keeper }

    /// <summary>What tapping the keeper button does.</summary>
    public enum KeeperAction
    {
        /// <summary>Nothing (disabled).</summary>
        None,
        /// <summary><c>lease.add</c>: approved users and admins keep it themselves.</summary>
        Lease,
        /// <summary><c>access.request</c>: anonymous users ask the admin.</summary>
        Request,
        /// <summary><c>lease.remove</c>: stop keeping.</summary>
        Release,
    }

    /// <summary>
    /// The keeper button: its look, whether it can be tapped, what a tap does and whether that is confirmed first, the
    /// bookmark icon, the accessible label (the state in words, so it does not rely on colour) and an optional note.
    /// </summary>
    public sealed record KeeperState(KeeperLook Look, bool Enabled, KeeperAction Tap, bool Confirm, string Icon, string Label, string? Note);

    /// <summary>The keeper button from the relay's status for this conversation, my access and whether we are connected.</summary>
    public static KeeperState Keeper(ConversationStatus? status, string access, bool connected)
    {
        if (!connected || status is null)
            return new(KeeperLook.Offline, false, KeeperAction.None, false, "bi-bookmark", "Keeper: offline", null);
        if (status.Mine)
            return new(KeeperLook.Keeper, true, KeeperAction.Release, !status.Kept, "bi-bookmark-fill", "Keeper: you keep this history. Tap to stop keeping", null);
        if (status.Request == AccessRequestStates.Pending)
            return new(KeeperLook.Waiting, false, KeeperAction.None, false, "bi-bookmark", "Keeper: waiting for approval", null);
        var denied = status.Request == AccessRequestStates.Denied;
        var tap = access is ServicesAccess.Approved or ServicesAccess.Admin ? KeeperAction.Lease : KeeperAction.Request;
        return new(KeeperLook.NotKeeper, true, tap, true, "bi-bookmark",
            tap == KeeperAction.Lease ? "Keeper: not keeping. Tap to keep this history" : "Keeper: not keeping. Tap to ask the admin to keep this history",
            denied ? "Not approved by the admin. Tap to ask again" : null);
    }

    /// <summary>The status line: who keeps it. Null status means we do not know (offline). A DM is "held until delivered".</summary>
    public static string StatusText(ConversationStatus? status, bool direct = false) => status switch
    {
        null => "Unknown (offline)",
        { Kept: true } => "Stored · kept by the admin",
        { Mine: true } => direct ? "Held until delivered" : "Stored",
        { Request: AccessRequestStates.Pending } => "Waiting for the admin's approval",
        { Request: AccessRequestStates.Denied } => "Not approved by the admin",
        { Stored: true } => direct ? "Held until delivered · by the other person" : "Stored · by another user",
        _ => "Not stored on the server",
    };

    /// <summary>The cloud icon (thread header pills and the map). It follows the load switch, not the keeper button.</summary>
    public static string CloudIcon(ConversationStatus? status, bool loading) => IsStored(status)
        ? (loading ? "bi-cloud-check-fill" : "bi-cloud-check")
        : "bi-cloud-slash";

    /// <summary>True when the cloud is drawn green (stored), false when grey.</summary>
    public static bool CloudStored(ConversationStatus? status) => IsStored(status);

    /// <summary>The cloud's accessible label, also part of the header pill's label.</summary>
    public static string CloudLabel(ConversationStatus? status, bool loading) => !IsStored(status)
        ? "History: not stored"
        : loading ? "History: stored, loading" : "History: stored, not loading";

    /// <summary>Text for the confirm step of tapping the yellow bookmark.</summary>
    public static string KeepPrompt(KeeperAction action, bool defaultKey, bool direct = false)
        => (action == KeeperAction.Request ? "This sends a request to the admin, who decides whether to keep it. " : "")
            + KeepWarning(defaultKey, direct);

    /// <summary>Connection → History, "Who can read stored history".</summary>
    public const string WhoCanReadSummary = "Only a conversation's members can download its stored history from the server. The messages stay encrypted, but the server sees who sent them and when. A channel that uses the public default key is readable by anyone. A direct message is deleted from the server once every app in it has saved it.";

    /// <summary>The privacy warning shown before keeping history. A default-key channel is readable by anyone, so it says so.</summary>
    public static string KeepWarning(bool defaultKey, bool direct = false) => defaultKey
        ? "Anyone can read this channel's history: it uses the public default key."
        : direct
            ? "The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when."
            : "Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when.";

    /// <summary>A specific reason for a failed lease, request or admin call.</summary>
    public static string ErrorMessage(string? error) => error switch
    {
        ServicesErrors.Forbidden => "The server refused: you are not approved for this. Ask the admin.",
        ServicesErrors.Busy => "The server is busy or its list is full. Try again later.",
        ServicesErrors.BadRequest => "The server didn't understand that request.",
        ServicesErrors.NotReady => "The server is starting. Try again in a moment.",
        RelayHistoryService.Unreachable => "The server didn't answer.",
        RelayHistoryService.NotOffered => "The server does not offer history.",
        "no-conversation" => "This conversation has no id yet.",
        null or "" => "Unknown error.",
        _ => $"The server said: {error}.",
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

    /// <summary>
    /// A conversation id as people read it: the channel name, or a DM with its two nodes. Reads the id a channel is kept by and
    /// the storage bucket the admin's usage list names; anything else is shown as it is.
    /// </summary>
    public static string ConversationLabel(string conversation, Func<uint, string>? nodeName = null)
    {
        ConversationId id;
        if (KeyedConversationId.TryParse(conversation, out var keyed)) id = keyed.Bucket;
        else if (!ConversationId.TryParse(conversation, out id)) return conversation;
        if (!id.IsDirect) return id.ChannelName!;
        nodeName ??= n => $"!{n:x8}";
        // A DM is filed by its two public keys (a web app's) or by node numbers (a radio's); the node a key makes only names it here.
        var (a, b) = id.HasKeys
            ? (MeshNodeNumber.FromPublicKey(Convert.FromHexString(id.KeyLo!)), MeshNodeNumber.FromPublicKey(Convert.FromHexString(id.KeyHi!)))
            : (id.NodeA, id.NodeB);
        return $"DM {nodeName(a)} / {nodeName(b)}";
    }
}
