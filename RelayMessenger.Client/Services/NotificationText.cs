namespace RelayMessenger.Client.Services;

/// <summary>Whether notifications work: the colour of the header's bell and of the Settings switch (same four values as <see cref="LocationSignal"/>).</summary>
public enum NotificationSignal
{
    /// <summary>Grey: switched off, never tried, or not available here.</summary>
    Off,
    /// <summary>Green: on and allowed.</summary>
    Working,
    /// <summary>Yellow: waiting for the browser's permission.</summary>
    Looking,
    /// <summary>Red: blocked, closed without an answer, or showing failed.</summary>
    Problem,
}

/// <summary>Why notifications cannot be offered at all on this device.</summary>
public enum NotificationAvailability
{
    Available,
    /// <summary>The browser has no notifications.</summary>
    NoSupport,
    /// <summary>Not a secure page (neither HTTPS nor localhost).</summary>
    Insecure,
    /// <summary>iPhone or iPad in Safari: notifications work only for an app on the Home Screen.</summary>
    IosBrowser,
}

/// <summary>What a notification says (the wording of docs/web-notifications-plan.md).</summary>
public static class NotificationText
{
    /// <summary>The body is cut to this many characters, the closing "…" included.</summary>
    public const int MaxBodyLength = 140;

    /// <summary>The channel name, or the sender's name for a direct message.</summary>
    public static string Title(ChatMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return message.IsDirect ? Sender(message) : message.Channel ?? "";
    }

    /// <summary><c>Sender: text</c> for a channel, <c>text</c> for a DM, cut to 140 characters; without <paramref name="showText"/> "New message from sender".</summary>
    public static string Body(ChatMessage message, bool showText)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!showText) return $"New message from {Sender(message)}";
        return Cut(message.IsDirect ? message.Text : $"{Sender(message)}: {message.Text}");
    }

    // A node without NodeInfo has no name yet: its id is what the thread shows.
    private static string Sender(ChatMessage m) => string.IsNullOrWhiteSpace(m.FromName) ? $"!{m.From:x8}" : m.FromName;

    private static string Cut(string text)
    {
        if (text.Length <= MaxBodyLength) return text;
        var end = MaxBodyLength - 1;
        // Never split an emoji's surrogate pair: half of one is not text.
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd() + "…";
    }
}

/// <summary>The words of the Settings switch: the line under it, the steps, the footer, the unavailable texts and the accordion summary.</summary>
public static class NotificationHelp
{
    public const string NeverTriedNote = "Get a notification for new messages when the app isn't in front. Your browser will ask for permission.";
    public const string AskingNote = "Waiting for your browser's permission…";
    public const string OnNote = "On: you'll be notified of new messages when the app isn't in front.";
    public const string ClosedNote = "The question was closed without an answer. Turn this on to try again.";
    public const string RefusedNote = "Your browser blocks notifications for this site and won't ask again. Allow them as described here, then turn this on again.";
    public const string NowBlockedNote = "Your browser now blocks notifications for this site. Allow them as described here, then turn this off and on again.";
    public const string NowAskNote = "Your browser no longer allows notifications for this site. Turn this off and on again to allow them.";

    public const string NotSupportedText = "This browser can't show notifications. Try a current Chrome, Safari, Firefox or Edge.";
    public const string InsecureText = "Notifications need a secure connection (HTTPS or localhost).";
    public const string IosBrowserText = "On iPhone, notifications work only for an app on your Home Screen: tap Share, then Add to Home Screen, and open the app from there.";

    /// <summary>The line under the switch (<c>notify-switch-note</c>). The steps for a blocked site are separate (<see cref="BlockedSteps"/>).</summary>
    /// <param name="requested">The user asked the browser for permission since the page loaded (tells "never tried" from "closed" and "refused").</param>
    public static string Note(bool isOn, bool starting, string permission, bool requested, string device, string? lastError)
    {
        if (lastError is not null) return $"Couldn't show a notification: {lastError}";
        if (starting) return AskingNote;
        if (isOn)
            return permission switch
            {
                "granted" => OnNote,
                "denied" => NowBlockedNote,
                _ => NowAskNote,
            };
        if (!requested) return NeverTriedNote;
        return permission switch
        {
            "denied" => RefusedNote,
            "default" => ClosedNote,
            _ => NeverTriedNote,
        };
    }

    /// <summary>The reason after "Couldn't show a notification: ", from what <c>ShowAsync</c> answered (<c>no-worker</c> or <c>error:&lt;message&gt;</c>).</summary>
    public static string ShowFailure(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return "no answer from the browser.";
        if (result == "no-worker") return "the app's background worker isn't running. Reload the page and try again.";
        if (result.StartsWith("error:", StringComparison.Ordinal))
        {
            var message = result[6..].Trim();
            return message.Length == 0 ? "the browser reported an error." : message;
        }
        return result;
    }

    /// <summary>Steps to allow notifications again, for this device only (<c>notify-steps</c>).</summary>
    public static string BlockedSteps(string device) => device switch
    {
        "ios" => "iPhone or iPad: open Settings > Notifications, find Relay, and turn on Allow Notifications.",
        "android" => "Android: tap the icon at the left end of the address bar > Permissions > Notifications > Allow. For the installed app, long-press its icon > App info > Notifications.",
        _ => "Computer: click the icon at the left end of the address bar, allow Notifications or reset the permission, then reload the page.",
    };

    /// <summary>The note under the switch that is always shown (<c>notify-footer</c>).</summary>
    public static string Footer(string device) => device == "ios"
        ? "Works only while the app is open. iPhone pauses it almost at once when you leave the app, so you'll mostly see new messages when you come back. The app must be on your Home Screen."
        : "Works while the app is open or just in the background. Your phone may pause it after a few minutes; you'll then see new messages when you come back.";

    /// <summary>Why notifications cannot be switched on here (<c>notify-unavailable</c>); empty when they can.</summary>
    public static string UnavailableText(NotificationAvailability availability) => availability switch
    {
        NotificationAvailability.NoSupport => NotSupportedText,
        NotificationAvailability.Insecure => InsecureText,
        NotificationAvailability.IosBrowser => IosBrowserText,
        _ => "",
    };

    /// <summary>The Settings accordion's summary: "Off", "Waiting for permission", "On · when the app isn't in front", "Blocked by the browser", "Needs permission again" or "Not available here".</summary>
    public static string Summary(bool isOn, bool starting, string permission, bool requested, NotificationAvailability availability, string? lastError)
    {
        if (availability != NotificationAvailability.Available) return "Not available here";
        if (starting) return "Waiting for permission";
        if (lastError is not null) return "Off";
        if (isOn)
            return permission switch
            {
                "granted" => "On · when the app isn't in front",
                "denied" => "Blocked by the browser",
                _ => "Needs permission again",
            };
        return requested && permission == "denied" ? "Blocked by the browser" : "Off";
    }
}

/// <summary>The header's bell and the sidebar's, in one place so they agree.</summary>
public static class NotificationBell
{
    /// <summary><c>bi-bell-fill</c> while on and working or red, <c>bi-bell</c> while asking, <c>bi-bell-slash</c> while off or unavailable.</summary>
    public static string Icon(NotificationSignal signal, bool isOn, NotificationAvailability availability)
    {
        if (availability != NotificationAvailability.Available) return "bi-bell-slash";
        return signal switch
        {
            NotificationSignal.Working => "bi-bell-fill",
            NotificationSignal.Looking => "bi-bell",
            NotificationSignal.Problem when isOn => "bi-bell-fill",
            _ => "bi-bell-slash",
        };
    }

    /// <summary>The pin's classes: ok, wait, off, idle.</summary>
    public static string CssClass(NotificationSignal signal) => signal switch
    {
        NotificationSignal.Working => "ok",
        NotificationSignal.Looking => "wait",
        NotificationSignal.Problem => "off",
        _ => "idle",
    };

    /// <summary>The label: the state plus "Open notification settings."</summary>
    public static string Title(NotificationSignal signal, bool isOn, NotificationAvailability availability)
    {
        var what = availability != NotificationAvailability.Available ? "Notifications are not available here"
            : signal switch
            {
                NotificationSignal.Working => "Notifications are on: you'll be notified of new messages when the app isn't in front",
                NotificationSignal.Looking => "Waiting for your browser's permission to notify you",
                NotificationSignal.Problem => isOn ? "Notifications are on, but your browser doesn't allow them" : "Notifications are off: they could not be switched on",
                _ => "Notifications are off",
            };
        return what + ". Open notification settings.";
    }

    /// <summary>The sidebar's label.</summary>
    public static string Short(NotificationSignal signal, NotificationAvailability availability)
    {
        if (availability != NotificationAvailability.Available) return "Notifications off";
        return signal switch
        {
            NotificationSignal.Working => "Notifications on",
            NotificationSignal.Looking => "Asking permission",
            NotificationSignal.Problem => "Notifications not working",
            _ => "Notifications off",
        };
    }
}
