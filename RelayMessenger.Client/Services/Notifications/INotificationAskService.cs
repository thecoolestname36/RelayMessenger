namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// The <c>NotificationAsk</c> popup's state (docs/relay-services-plan.md §3), queued after the location ask
/// (<c>Shared/LocationAsk.razor</c>). Asked once per chat (remembered per conversation whatever the answer): Allow turns that
/// chat's notifications on, Skip turns them off.
/// </summary>
public interface INotificationAskService
{
    /// <summary>The popup to show now, or null.</summary>
    NotificationAsk? Current { get; }

    event Action? OnChanged;

    /// <summary>After joining a channel whose link proposes notifications (<c>notify=1</c>). <paramref name="conversation"/> is its id.</summary>
    void AskAfterJoin(string conversation, string title);

    /// <summary>On opening a push-enabled DM while the browser permission is still <c>default</c>.</summary>
    void AskOnOpenDirect(string conversation, string title);

    /// <summary>The main button (<see cref="NotificationAsk.Action"/>); closes the popup with its result.</summary>
    Task AllowAsync();

    /// <summary>Skip: closes the popup, remembers it was asked, and turns that chat's notifications off.</summary>
    Task SkipAsync();

    /// <summary>Whether this chat was already asked (then only its settings page offers notifications again).</summary>
    bool WasAsked(string conversation);
}
