using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services.Approvals;

/// <summary>The words about approvals (docs/conversation-modes-plan.md §6, §9), kept out of the Razor files so they are unit-tested.</summary>
public static class ApprovalText
{
    public const string Ask = "Ask the admin";
    public const string AskAgain = "Ask again";
    /// <summary>What an admin sees where a user sees <see cref="Ask"/>: their own request is approved at once.</summary>
    public const string Approve = "Approve";
    public const string Waiting = "Waiting for the admin";
    public const string Refused = "Not approved by the admin";
    public const string NoServices = "This app has no Relay Services, so there is nobody to ask.";
    public const string NotSaved = "Save the channel first.";
    public const string Changed = "The request changed. The list is loaded again.";
    public const string RelayDoesNotAsk = "This relay does not ask, so Broadcast is not administered here.";

    /// <summary>The label of the button that asks.</summary>
    public static string Button(bool admin, bool refused) => admin ? Approve : refused ? AskAgain : Ask;

    /// <summary>Why Services refused, in words. <paramref name="otherSide"/>: with <c>side-taken</c>, the name of the channel there is.</summary>
    public static string Refusal(ServicesResult result, string? otherSide = null) => result.Unreachable ? NotificationText.Offline : result.Code switch
    {
        ServicesErrors.SideTaken => otherSide is null
            ? "This channel already exists on the server, with another name or key on the air. An admin can take back what is approved for it, to start over."
            : $"This channel already exists on the server: on the air it is {otherSide}.",
        ServicesErrors.NameTaken => "A channel with this name and another key already has history on this server. For history here, make a new channel with another name and share its link.",
        ServicesErrors.NotReady => "The server cannot do that now. Try again in a moment.",
        ServicesErrors.Busy => "Too many requests are waiting. Try again later.",
        ServicesErrors.Forbidden => "The server refused: you are not allowed to do that.",
        ServicesErrors.Changed => Changed,
        _ => "That did not work. Try again.",
    };

    /// <summary>
    /// What an admin must know about the two sides a request puts together, when this device cannot say that they are one channel; null when it
    /// can, or there is one side only.
    /// </summary>
    public static string? Sides(ChannelSides sides, IReadOnlyList<string> conversations)
    {
        var direct = conversations.FirstOrDefault(c => c.StartsWith("dc:", StringComparison.Ordinal)) is { Length: > 11 } id ? id.Substring(3, 8) + "…" : "";
        return sides switch
        {
            ChannelSides.Different => $"Do not approve this: it puts Direct channel {direct} together with another channel on the air. They are not one channel.",
            ChannelSides.Unknown => $"It puts Direct channel {direct} together with this channel on the air. Nobody but its members can check that they are one: approve it only if you trust who asks.",
            _ => null,
        };
    }

    /// <summary>
    /// What an admin sees of a request that names a Direct side alone, on a device without that channel: its id, and the name it has in what is
    /// approved, else in another open request. Only a member can check a name from a request, so the words say where it comes from.
    /// </summary>
    public static string UnknownName(string direct, IEnumerable<string[]> approved, IEnumerable<string[]> requested)
    {
        var id = $"Id {direct.Substring(3, 8)}…";
        if (Names(approved) is { Length: > 0 } known) return $"{id}, approved on the air as {known}";
        if (Names(requested) is { Length: > 0 } claimed) return $"{id}. Another request calls it {claimed}: only its members can check that.";
        return $"{id}, the server does not know its name";

        string Names(IEnumerable<string[]> together) => string.Join(", ", together
            .Where(sides => sides.Contains(direct, StringComparer.Ordinal))
            .SelectMany(sides => sides)
            .Select(side => KeyedConversationId.TryParse(side, out var parsed) ? parsed.ChannelName : null)
            .OfType<string>().Distinct(StringComparer.Ordinal));
    }

    /// <summary>The node numbers a yes for a message's Broadcast holds for, beside those of the two keys.</summary>
    public static string PeerNodes(IReadOnlyList<string> nodes)
        => $"Also approves node number{(nodes.Count == 1 ? "" : "s")} {string.Join(", ", nodes)}, which {(nodes.Count == 1 ? "does" : "do")} not come from the key (a radio with older firmware).";

    /// <summary>A service by its name, as a heading.</summary>
    public static string Name(string what) => what switch
    {
        ApprovalKinds.Broadcast => "Broadcast",
        ApprovalKinds.Notifications => "Notifications",
        _ => "History",
    };

    /// <summary>"Broadcast for Hikers, number 2".</summary>
    public static string Title(string what, string conversation, int? number)
        => $"{Name(what)} for {conversation}" + (number is { } n ? $", number {n}" : "");

    /// <summary>When something was asked or answered, in words: the time today, else the day.</summary>
    public static string When(long atMs)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(atMs).LocalDateTime;
        return at.Date == DateTime.Now.Date ? at.ToString("t") : at.ToString("MMM d");
    }

    /// <summary>An admin's button on what is approved. History is a setting of the conversation, on or off.</summary>
    public static string TakeBack(string what) => what == ApprovalKinds.History ? "Turn off" : "Take back";
    public const string Deny = "Deny";

    /// <summary>The question before an admin takes an approval back. <paramref name="message"/>: between two people.</summary>
    public static (string Title, string Body, string Action) TakeBackQuestion(string what, string conversation, bool message)
    {
        var both = message ? "both of you" : "all its members";
        var anyone = message ? "Either of you can ask again." : "Anyone in the channel can ask again.";
        var body = what switch
        {
            ApprovalKinds.History => $"The server deletes everything it has stored of this conversation at once, for {both}. This can't be undone. Messages on their devices stay.",
            ApprovalKinds.Notifications => $"Nothing alerts for it any more, for {both}.",
            _ => $"Web apps can no longer send on Broadcast there, for {both}.",
        };
        return ($"{TakeBack(what)} {Name(what).ToLowerInvariant()} for {conversation}?", $"{body} {anyone}", what == ApprovalKinds.History ? "Turn off and delete" : TakeBack(what));
    }

    public static string Icon(string what) => what switch
    {
        ApprovalKinds.Broadcast => "bi-broadcast",
        ApprovalKinds.Notifications => "bi-bell",
        _ => "bi-cloud-check",
    };
}
