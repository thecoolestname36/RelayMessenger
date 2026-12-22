namespace RelayMessenger.Client.Services.Direct;

/// <summary>The sentences a refused contact link gives. Provisional: kept in this one place so they can change.</summary>
public static class ContactInviteText
{
    public const string NotAContactLink = "That is not a contact link.";
    public const string Damaged = "The link is damaged or incomplete.";
    public const string WrongNode = "The node number in this link does not belong to its key.";

    public static string KeyDiffers(string name) => $"This link has a different key than the one you have for {name}.";
}

/// <summary>
/// Opens a contact link for the three places that take one: the address the app was opened with, "Join link" and a link in a
/// message. Opened: the DM's thread appears and opens. The user's own link does nothing and is no error. A refused link sets
/// <see cref="Error"/>, which the view shows until <see cref="Dismiss"/>. Publishes nothing: the first Direct text is the user's to write.
/// </summary>
public sealed class ContactInvites(MessageRouterService router, ConversationService conversations, AppNavigationState navigation, NodeService nodes)
{
    /// <summary>Why the link was refused (shown to the user), or null.</summary>
    public string? Error { get; private set; }

    public event Action? OnChanged;

    /// <summary>True when the link was opened or was our own; false (with <see cref="Error"/> set) when it was refused.</summary>
    public async Task<bool> OpenAsync(string link)
    {
        var result = await router.OpenContactLinkAsync(link).ConfigureAwait(false);
        switch (result.Outcome)
        {
            case ContactOutcome.Opened when result.Peer is { } peer:
                var key = ConversationKey.ForDirect(peer);
                conversations.EnsureThread(key);
                navigation.OpenConversation(key);
                Error = null;
                break;
            case ContactOutcome.OwnLink:
                Error = null;
                break;
            default:
                Error = result.Outcome switch
                {
                    ContactOutcome.Damaged => ContactInviteText.Damaged,
                    ContactOutcome.WrongNode => ContactInviteText.WrongNode,
                    ContactOutcome.KeyDiffers => ContactInviteText.KeyDiffers(result.Peer is { } node ? nodes.DisplayName(node) : "this person"),
                    _ => ContactInviteText.NotAContactLink,
                };
                break;
        }
        OnChanged?.Invoke();
        return Error is null;
    }

    public void Dismiss()
    {
        if (Error is null) return;
        Error = null;
        OnChanged?.Invoke();
    }
}
