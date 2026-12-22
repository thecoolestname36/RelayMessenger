namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// The <c>NotificationAsk</c> popup's state (docs/relay-services-plan.md §3), after <c>LocationSharingService.BeforeAdding</c> /
/// <c>AskIfNeeded</c> and <c>Shared/LocationAsk.razor</c>, queued after the location ask. Asked once per chat (remembered per
/// conversation whatever the answer); Skip turns that chat's notifications off. Permission already granted and nothing
/// else needed = no popup, just register.
/// </summary>
public interface INotificationAskService
{
    /// <summary>The popup to show now, or null.</summary>
    NotificationAsk? Current { get; }

    event Action? OnChanged;

    /// <summary>After saving an imported channel whose notification switch is on (<c>notify=1</c>). <paramref name="conversation"/> is its id.</summary>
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
