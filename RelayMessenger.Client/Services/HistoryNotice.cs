using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.History;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The wording and small decisions behind the history UI (storage notice, warning, the thread's top), kept out of the
/// Razor files so they are unit-tested.
/// </summary>
public static class HistoryNotice
{
    /// <summary>True when the relay stores this conversation's history.</summary>
    public static bool IsStored(ConversationStatus? status) => status is { Stored: true };

    /// <summary>
    /// What stored history means for privacy. Null when nothing is stored (nothing to warn about).
    /// A channel on a default key, or with none, is readable by anyone, so it gets the stronger sentence.
    /// </summary>
    public static string? Warning(ConversationStatus? status, string? psk)
        => IsStored(status) ? StoreWarning(IsDefaultKey(psk), keyless: ChannelKey.KindOf(psk) == ChannelKeyKind.None) : null;

    /// <summary>True for one of the well-known default keys (as Meshtastic's "AQ==").</summary>
    public static bool IsDefaultKey(string? psk) => ChannelKey.KindOf(psk) == ChannelKeyKind.Public;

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

    /// <summary>Who this key is to Relay Services.</summary>
    public static string AccessText(string access) => access == ServicesAccess.Admin ? "Admin" : "Anonymous";

    // ---- The history rows of a conversation's settings (docs/conversation-modes-plan.md §6, §9) ----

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

    /// <summary>The line under "History": how far it is approved. <paramref name="direct"/>: a conversation between two people.</summary>
    public static string StatusText(ApprovalState state, bool direct) => state switch
    {
        ApprovalState.Approved => direct ? "Kept on the server until both of you have it." : "Kept on the server for its members.",
        ApprovalState.Pending => "Waiting for the admin's approval.",
        ApprovalState.Denied => "Not approved by the admin.",
        ApprovalState.None => "Not stored on the server.",
        _ => "Unknown (offline)",
    };

    /// <summary>A channel's history was approved before the server knew that radios use the channel, so theirs is left out.</summary>
    public const string RadiosLeftOut = "Messages from radios are not kept yet.";
    public const string RadiosAsked = "Messages from radios: waiting for the admin's approval.";

    /// <summary>The cloud icon (thread header pills and the map). It follows the load switch.</summary>
    public static string CloudIcon(ConversationStatus? status, bool loading) => IsStored(status)
        ? (loading ? "bi-cloud-check-fill" : "bi-cloud-check")
        : "bi-cloud-slash";

    /// <summary>True when the cloud is drawn green (stored), false when grey.</summary>
    public static bool CloudStored(ConversationStatus? status) => IsStored(status);

    /// <summary>The cloud's accessible label, also part of the header pill's label.</summary>
    public static string CloudLabel(ConversationStatus? status, bool loading) => !IsStored(status)
        ? "History: not stored"
        : loading ? "History: stored, loading" : "History: stored, not loading";

    /// <summary>Connection → History, "Who can read stored history".</summary>
    public const string WhoCanReadSummary = "Only a conversation's members, each from when they joined. The messages stay encrypted, but the server sees who sent them and when. A channel with the default key is readable by anyone.";

    /// <summary>The privacy warning of stored history. A default-key channel, and one with no key, is readable by anyone, so it says so.</summary>
    public static string StoreWarning(bool defaultKey, bool direct = false, bool keyless = false) => keyless
        ? "Anyone who knows the name can read this channel's history: it has no encryption."
        : defaultKey
            ? "Anyone can read this channel's history: it uses the public default key."
            : direct
                ? "The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when."
                : "Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when.";

    /// <summary>The confirm step of ending a message conversation's history.</summary>
    public const string EndPrompt = "The server deletes what it still holds of this conversation, for both of you. Messages on your devices stay. Either of you can ask again.";

    // ---- Key check for approval requests ----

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
    /// A conversation id as people read it: the channel name, the start of the id of a channel's Direct side (which tells no name), or
    /// a DM with its two nodes. Reads the id a channel is kept by and the storage bucket the admin's usage list names; anything else
    /// is shown as it is.
    /// </summary>
    public static string ConversationLabel(string conversation, Func<uint, string>? nodeName = null)
    {
        ConversationId id;
        if (KeyedConversationId.TryParse(conversation, out var keyed)) id = keyed.Bucket;
        else if (!ConversationId.TryParse(conversation, out id)) return conversation;
        if (id.ChannelId is { } direct) return $"Direct channel {direct[..8]}…";
        if (!id.IsMessage) return id.ChannelName!;
        nodeName ??= n => $"!{n:x8}";
        // A DM is filed by its two public keys (a web app's) or by node numbers (a radio's); the node a key makes only names it here.
        var (a, b) = id.HasKeys
            ? (MeshNodeNumber.FromPublicKey(Convert.FromHexString(id.KeyLo!)), MeshNodeNumber.FromPublicKey(Convert.FromHexString(id.KeyHi!)))
            : (id.NodeA, id.NodeB);
        return $"DM {nodeName(a)} / {nodeName(b)}";
    }
}
