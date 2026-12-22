namespace RelayMessenger.Client.Services;

/// <summary>
/// The notification switch in the invite page's draft (<c>Views/Settings/ChannelEditor</c>): only what the user changed is
/// kept, so the rest follows the stored channel, <c>existing</c> (null for a new one; on an invite, the one the typed name
/// picks). The link's <c>notify=1</c> only presets the switch (<c>offered</c>): it grants nothing and never turns a switch off.
/// </summary>
public sealed record NotifyDraft(bool? Notify = null)
{
    public bool NotifyFor(bool offered, ChannelConfig? existing) => Notify ?? (offered || existing?.Notify == true);

    /// <summary>The draft after the switch changed to <paramref name="on"/>; back at the start it counts as untouched.</summary>
    public static NotifyDraft From(bool on, bool offered, ChannelConfig? existing)
        => on == new NotifyDraft().NotifyFor(offered, existing) ? new() : new(on);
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
