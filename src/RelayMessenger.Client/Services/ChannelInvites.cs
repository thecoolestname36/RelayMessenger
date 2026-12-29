namespace RelayMessenger.Client.Services;

/// <summary>
/// A channel invite that is being joined, or waits for the user's answer (<c>Shared/ChannelJoinDialog</c>): from the link the app was opened
/// with (<c>Pages/Index.razor</c>) or one pasted in Conversations → "Join link".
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
