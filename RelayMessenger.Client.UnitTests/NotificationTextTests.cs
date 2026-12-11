using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class NotificationTextTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private static ChatMessage Channel(string text, string fromName = "Ann", string channel = "LongFast")
        => new(1, 0xA1, 0xFFFFFFFF, fromName, text, channel, false, false, Now);

    private static ChatMessage Direct(string text, string fromName = "Bob")
        => new(2, 0xB2, 0xA1, fromName, text, null, true, false, Now);

    // ---- Title and body ----

    [Fact]
    public void Title_IsTheChannelName_OrTheSendersNameForADm()
    {
        Assert.Equal("LongFast", NotificationText.Title(Channel("hi")));
        Assert.Equal("Bob", NotificationText.Title(Direct("hi")));
    }

    [Fact]
    public void Body_ChannelHasTheSenderInFront_DmIsJustTheText()
    {
        Assert.Equal("Ann: hello there", NotificationText.Body(Channel("hello there"), showText: true));
        Assert.Equal("hello there", NotificationText.Body(Direct("hello there"), showText: true));
    }

    [Fact]
    public void Body_WithoutShowText_NamesOnlyTheSender()
    {
        Assert.Equal("New message from Ann", NotificationText.Body(Channel("secret"), showText: false));
        Assert.Equal("New message from Bob", NotificationText.Body(Direct("secret"), showText: false));
    }

    [Fact]
    public void ASenderWithoutAName_IsShownByItsId()
    {
        Assert.Equal("!000000b2", NotificationText.Title(Direct("hi", fromName: "")));
        Assert.Equal("New message from !000000a1", NotificationText.Body(Channel("hi", fromName: " "), showText: false));
        Assert.Equal("!000000a1: hi", NotificationText.Body(Channel("hi", fromName: ""), showText: true));
    }

    [Fact]
    public void Body_IsCutTo140Characters_WithAnEllipsis()
    {
        var body = NotificationText.Body(Direct(new string('x', 300)), showText: true);

        Assert.Equal(140, body.Length);
        Assert.Equal(new string('x', 139) + "…", body);
    }

    [Fact]
    public void Body_ExactlyAtTheLimit_IsNotCut()
    {
        var text = new string('x', 140);

        Assert.Equal(text, NotificationText.Body(Direct(text), showText: true));
        Assert.EndsWith("…", NotificationText.Body(Direct(text + "y"), showText: true)); // one more is cut
    }

    [Fact]
    public void Body_ThatCountsTheSenderPrefix_CutsTheWholeLine()
    {
        var body = NotificationText.Body(Channel(new string('x', 300), fromName: "Ann"), showText: true);

        Assert.Equal(140, body.Length);
        Assert.StartsWith("Ann: xxx", body);
        Assert.EndsWith("…", body);
    }

    [Fact]
    public void Body_NeverSplitsAnEmoji()
    {
        // 138 characters, then an emoji (two UTF-16 units) that would straddle the cut at 139.
        var text = new string('x', 138) + "\U0001F600" + "tail";

        var body = NotificationText.Body(Direct(text), showText: true);

        Assert.Equal(new string('x', 138) + "…", body);
    }

    [Fact]
    public void Body_WithoutShowText_IsNotCut()
    {
        var name = new string('n', 200);

        Assert.Equal($"New message from {name}", NotificationText.Body(Direct("x", name), showText: false));
    }

    // ---- The line under the switch: one row per state of the plan's table ----

    [Fact]
    public void Note_NeverTried()
        => Assert.Equal("Get a notification for new messages when the app isn't in front. Your browser will ask for permission.",
            NotificationHelp.Note(false, false, "default", false, "desktop", null));

    [Fact]
    public void Note_Asking()
        => Assert.Equal("Waiting for your browser's permission…", NotificationHelp.Note(true, true, "default", false, "desktop", null));

    [Fact]
    public void Note_Allowed()
        => Assert.Equal("On: you'll be notified of new messages when the app isn't in front.", NotificationHelp.Note(true, false, "granted", true, "desktop", null));

    [Fact]
    public void Note_QuestionClosed()
        => Assert.Equal("The question was closed without an answer. Turn this on to try again.", NotificationHelp.Note(false, false, "default", true, "desktop", null));

    [Fact]
    public void Note_Refused()
        => Assert.Equal("Your browser blocks notifications for this site and won't ask again. Allow them as described here, then turn this on again.",
            NotificationHelp.Note(false, false, "denied", true, "desktop", null));

    [Fact]
    public void Note_WasOnNowDenied()
        => Assert.Equal("Your browser now blocks notifications for this site. Allow them as described here, then turn this off and on again.",
            NotificationHelp.Note(true, false, "denied", false, "desktop", null));

    [Fact]
    public void Note_WasOnNowDefault()
        => Assert.Equal("Your browser no longer allows notifications for this site. Turn this off and on again to allow them.",
            NotificationHelp.Note(true, false, "default", false, "desktop", null));

    [Fact]
    public void Note_ShowingFailed_NamesTheReason_AndWinsOverEverythingElse()
        => Assert.Equal("Couldn't show a notification: no luck", NotificationHelp.Note(false, false, "granted", true, "desktop", "no luck"));

    [Theory]
    [InlineData("no-worker", "the app's background worker isn't running. Reload the page and try again.")]
    [InlineData("error:boom", "boom")]
    [InlineData("error:", "the browser reported an error.")]
    [InlineData("", "no answer from the browser.")]
    [InlineData(null, "no answer from the browser.")]
    [InlineData("whatever", "whatever")]
    public void ShowFailure_WordsWhatTheBrowserAnswered(string? result, string expected)
        => Assert.Equal(expected, NotificationHelp.ShowFailure(result));

    // ---- Steps, footer, unavailable ----

    [Fact]
    public void BlockedSteps_AreForThisDeviceOnly()
    {
        Assert.Equal("iPhone or iPad: open Settings > Notifications, find Relay, and turn on Allow Notifications.", NotificationHelp.BlockedSteps("ios"));
        Assert.Equal("Android: tap the icon at the left end of the address bar > Permissions > Notifications > Allow. For the installed app, long-press its icon > App info > Notifications.",
            NotificationHelp.BlockedSteps("android"));
        Assert.Equal("Computer: click the icon at the left end of the address bar, allow Notifications or reset the permission, then reload the page.",
            NotificationHelp.BlockedSteps("desktop"));
        Assert.Equal(NotificationHelp.BlockedSteps("desktop"), NotificationHelp.BlockedSteps("anything else"));
    }

    [Fact]
    public void Footer_HasAnIosVersion_AndADefault()
    {
        Assert.Equal("Works while the app is open or just in the background. Your phone may pause it after a few minutes; you'll then see new messages when you come back.",
            NotificationHelp.Footer("android"));
        Assert.Equal(NotificationHelp.Footer("android"), NotificationHelp.Footer("desktop"));
        Assert.Equal("Works only while the app is open. iPhone pauses it almost at once when you leave the app, so you'll mostly see new messages when you come back. The app must be on your Home Screen.",
            NotificationHelp.Footer("ios"));
    }

    [Fact]
    public void UnavailableText_NamesWhyNotificationsCannotBeOffered()
    {
        Assert.Equal("This browser can't show notifications. Try a current Chrome, Safari, Firefox or Edge.", NotificationHelp.UnavailableText(NotificationAvailability.NoSupport));
        Assert.Equal("Notifications need a secure connection (HTTPS or localhost).", NotificationHelp.UnavailableText(NotificationAvailability.Insecure));
        Assert.Equal("On iPhone, notifications work only for an app on your Home Screen: tap Share, then Add to Home Screen, and open the app from there.",
            NotificationHelp.UnavailableText(NotificationAvailability.IosBrowser));
        Assert.Equal("", NotificationHelp.UnavailableText(NotificationAvailability.Available));
    }

    // ---- The accordion's summary ----

    [Theory]
    [InlineData(false, false, "default", false, NotificationAvailability.Available, null, "Off")]
    [InlineData(true, true, "default", false, NotificationAvailability.Available, null, "Waiting for permission")]
    [InlineData(true, false, "granted", true, NotificationAvailability.Available, null, "On · when the app isn't in front")]
    [InlineData(true, false, "denied", false, NotificationAvailability.Available, null, "Blocked by the browser")]
    [InlineData(false, false, "denied", true, NotificationAvailability.Available, null, "Blocked by the browser")]
    [InlineData(true, false, "default", false, NotificationAvailability.Available, null, "Needs permission again")]
    [InlineData(false, false, "default", true, NotificationAvailability.Available, null, "Off")]
    [InlineData(false, false, "granted", true, NotificationAvailability.Available, "failed", "Off")]
    [InlineData(false, false, "default", false, NotificationAvailability.NoSupport, null, "Not available here")]
    [InlineData(true, false, "granted", false, NotificationAvailability.Insecure, null, "Not available here")]
    [InlineData(false, false, "default", false, NotificationAvailability.IosBrowser, null, "Not available here")]
    public void Summary_FollowsTheState(bool on, bool starting, string permission, bool requested, NotificationAvailability availability, string? error, string expected)
        => Assert.Equal(expected, NotificationHelp.Summary(on, starting, permission, requested, availability, error));

    // ---- The bell ----

    [Theory]
    [InlineData(NotificationSignal.Off, false, "bi-bell-slash", "idle")]
    [InlineData(NotificationSignal.Looking, true, "bi-bell", "wait")]
    [InlineData(NotificationSignal.Working, true, "bi-bell-fill", "ok")]
    [InlineData(NotificationSignal.Problem, true, "bi-bell-fill", "off")]
    [InlineData(NotificationSignal.Problem, false, "bi-bell-slash", "off")]
    public void Bell_ShapeAndColour(NotificationSignal signal, bool on, string icon, string css)
    {
        Assert.Equal(icon, NotificationBell.Icon(signal, on, NotificationAvailability.Available));
        Assert.Equal(css, NotificationBell.CssClass(signal));
    }

    [Theory]
    [InlineData(NotificationAvailability.NoSupport)]
    [InlineData(NotificationAvailability.Insecure)]
    [InlineData(NotificationAvailability.IosBrowser)]
    public void Bell_IsCrossedOut_WhenUnavailable(NotificationAvailability availability)
    {
        Assert.Equal("bi-bell-slash", NotificationBell.Icon(NotificationSignal.Working, true, availability));
        Assert.EndsWith("Open notification settings.", NotificationBell.Title(NotificationSignal.Off, false, availability));
        Assert.Contains("not available", NotificationBell.Title(NotificationSignal.Off, false, availability));
        Assert.Equal("Notifications off", NotificationBell.Short(NotificationSignal.Working, availability));
    }

    [Fact]
    public void Bell_TitleIsTheStateThenTheInvitation()
    {
        foreach (var signal in Enum.GetValues<NotificationSignal>())
            Assert.EndsWith(". Open notification settings.", NotificationBell.Title(signal, true, NotificationAvailability.Available));
        Assert.StartsWith("Notifications are on:", NotificationBell.Title(NotificationSignal.Working, true, NotificationAvailability.Available));
        Assert.StartsWith("Waiting for your browser's permission", NotificationBell.Title(NotificationSignal.Looking, true, NotificationAvailability.Available));
        Assert.StartsWith("Notifications are off", NotificationBell.Title(NotificationSignal.Off, false, NotificationAvailability.Available));
        Assert.NotEqual(NotificationBell.Title(NotificationSignal.Problem, true, NotificationAvailability.Available),
            NotificationBell.Title(NotificationSignal.Problem, false, NotificationAvailability.Available));
    }

    [Fact]
    public void Bell_ShortLabels()
    {
        Assert.Equal("Notifications on", NotificationBell.Short(NotificationSignal.Working, NotificationAvailability.Available));
        Assert.Equal("Asking permission", NotificationBell.Short(NotificationSignal.Looking, NotificationAvailability.Available));
        Assert.Equal("Notifications not working", NotificationBell.Short(NotificationSignal.Problem, NotificationAvailability.Available));
        Assert.Equal("Notifications off", NotificationBell.Short(NotificationSignal.Off, NotificationAvailability.Available));
    }
}
