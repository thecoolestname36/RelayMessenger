namespace RelayMessenger.Client.Services;

/// <summary>
/// What the other person's device said about one of our direct messages (docs/dm-confirmation-plan.md); saved with the message,
/// so the numbers stay as they are.
/// </summary>
public enum Receipt
{
    /// <summary>Nothing was heard (yet).</summary>
    None = 0,
    /// <summary>Their device has the message.</summary>
    Delivered = 1,
    /// <summary>Their web app is Direct and dropped this Broadcast text (a <c>mode</c> listed it).</summary>
    Ignored = 2,
    /// <summary>Their radio has no key for us (<c>PKI_UNKNOWN_PUBKEY</c>).</summary>
    NeedsKey = 3,
    /// <summary>Their radio has a key for us but could not read the message (<c>NO_CHANNEL</c>).</summary>
    Unreadable = 4,
}

public static class Receipts
{
    /// <summary>Their device said that it could not take the message: it can be sent again.</summary>
    public static bool IsRefusal(this Receipt receipt) => receipt is Receipt.Ignored or Receipt.NeedsKey or Receipt.Unreadable;

    /// <summary>A receipt only moves up: "delivered" replaces anything and nothing replaces it; a refusal counts only while nothing was heard.</summary>
    public static bool Replaces(this Receipt heard, Receipt known)
        => known != Receipt.Delivered && heard != Receipt.None && (heard == Receipt.Delivered || known == Receipt.None);
}
