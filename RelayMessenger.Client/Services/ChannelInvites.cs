namespace RelayMessenger.Client.Services;

/// <summary>
/// The notification switch and key in the channel page's draft (<c>Views/Settings/ChannelEditor</c>): only what the user
/// changed is kept, so the rest follows the stored channel, <c>existing</c> (null for a new one; on an invite, the one the
/// typed name picks).
/// <c>startsOn</c> is <see cref="NotificationService.StartsOn"/> for the link's key, as the invite page opened (else false).
/// </summary>
public sealed record NotifyDraft(bool? Notify = null, bool KeyChanged = false, string? Key = null)
{
    public bool NotifyFor(bool startsOn, ChannelConfig? existing) => Notify ?? (startsOn || existing?.Notify == true);

    /// <summary>The link's key, else the saved one (an invite never removes a key), unless the user changed it.</summary>
    public string? KeyFor(string? offered, ChannelConfig? existing) => KeyChanged ? Key : offered ?? existing?.PushKey;

    /// <summary>The draft after the Notifications row changed it to <paramref name="changed"/>; back at the start it counts as untouched.</summary>
    public static NotifyDraft From(ChannelConfig changed, bool startsOn, string? offered, ChannelConfig? existing)
    {
        var start = new NotifyDraft();
        var key = string.IsNullOrWhiteSpace(changed.PushKey) ? null : changed.PushKey.Trim();
        var keyChanged = key != start.KeyFor(offered, existing);
        return new(changed.Notify == start.NotifyFor(startsOn, existing) ? null : changed.Notify, keyChanged, keyChanged ? key : null);
    }
}

/// <summary>
/// A channel invite waiting for the user's answer (<c>Shared/ChannelJoinDialog</c>): from the link the app was opened
/// with (<c>Pages/Index.razor</c>) or one pasted in Conversations → "+" → "Join from a link".
/// </summary>
public sealed class ChannelInvites
{
    /// <summary>The channels offered, or null when no invite is waiting.</summary>
    public IReadOnlyList<ChannelConfig>? Pending { get; private set; }

    /// <summary>Why the link could not be read (shown instead of the offer), or null.</summary>
    public string? Error { get; private set; }

    public event Action? OnChanged;

    /// <summary>Reads <paramref name="link"/> (a link or payload) and offers its channels, or shows why it can't.</summary>
    public bool Offer(string link)
    {
        if (ChannelLink.TryParse(link, out var channels, out var error))
        {
            Pending = channels;
            Error = null;
        }
        else
        {
            Pending = null;
            Error = error;
        }
        OnChanged?.Invoke();
        return Error is null;
    }

    public void Dismiss()
    {
        if (Pending is null && Error is null) return;
        Pending = null;
        Error = null;
        OnChanged?.Invoke();
    }
}
