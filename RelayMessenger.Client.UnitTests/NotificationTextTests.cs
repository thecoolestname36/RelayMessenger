using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The Notifications row's status table (docs/push-notifications-poc-plan.md "Client UI") and the key mask.</summary>
public class NotificationTextTests
{
    private const string Key = "abcdefghijklmnop-_12WXYZ";

    [Theory]
    // supported, permission, switch on, has key, check, registered -> state, badge, text
    [InlineData(true, "default", false, false, KeyCheck.None, false, NotificationState.Off, "grey", "Off")]
    [InlineData(true, "granted", false, true, KeyCheck.Accepted, false, NotificationState.Off, "grey", "Off")]
    [InlineData(true, "granted", false, true, KeyCheck.Unreachable, false, NotificationState.Off, "grey", "Off")]
    [InlineData(true, "default", false, true, KeyCheck.Rejected, false, NotificationState.OffKeyRejected, "red", "Key not accepted. Ask for a new invite.")]
    [InlineData(true, "granted", true, false, KeyCheck.None, false, NotificationState.NoKey, "yellow", "Paste a key from an invite.")]
    [InlineData(true, "granted", true, true, KeyCheck.None, false, NotificationState.Checking, "yellow", "Checking…")]
    [InlineData(true, "default", true, true, KeyCheck.Checking, false, NotificationState.Checking, "yellow", "Checking…")]
    [InlineData(true, "granted", true, true, KeyCheck.Unreachable, true, NotificationState.Unreachable, "yellow", "Can't reach the notification service.")]
    [InlineData(true, "default", true, true, KeyCheck.Accepted, false, NotificationState.NeedsPermission, "yellow", "Allow notifications.")]
    [InlineData(true, "granted", true, true, KeyCheck.Accepted, false, NotificationState.Checking, "yellow", "Checking…")]
    [InlineData(true, "granted", true, true, KeyCheck.Accepted, true, NotificationState.On, "green", "On")]
    [InlineData(true, "granted", true, true, KeyCheck.Rejected, true, NotificationState.KeyRejected, "red", "Key not accepted. Ask for a new invite.")]
    [InlineData(true, "denied", true, true, KeyCheck.Accepted, true, NotificationState.Blocked, "grey", "Blocked in browser settings.")]
    [InlineData(true, "denied", false, true, KeyCheck.Rejected, false, NotificationState.Blocked, "grey", "Blocked in browser settings.")]
    [InlineData(false, "granted", true, true, KeyCheck.Accepted, true, NotificationState.NotSupported, "grey", "Not supported on this device.")]
    [InlineData(false, "denied", false, false, KeyCheck.None, false, NotificationState.NotSupported, "grey", "Not supported on this device.")]
    public void StatusTable(bool supported, string permission, bool on, bool hasKey, KeyCheck check, bool registered,
        NotificationState expected, string badge, string text)
    {
        var state = NotificationText.State(supported, permission, on, hasKey, check, registered);

        Assert.Equal(expected, state);
        Assert.Equal(badge, NotificationText.Color(state));
        Assert.Equal(text, NotificationText.Text(state));
    }

    [Fact]
    public void EveryState_HasAText_AndItsOwnName()
    {
        var states = Enum.GetValues<NotificationState>();

        Assert.All(states, s => Assert.NotEmpty(NotificationText.Text(s)));
        Assert.Equal(states.Length, states.Select(NotificationText.StateName).Distinct().Count());
    }

    [Theory]
    [InlineData(true, "default", true)]
    [InlineData(true, "granted", true)]
    [InlineData(true, "denied", false)]
    [InlineData(false, "granted", false)]
    public void TheSwitch_IsDisabled_OnlyWhenBlockedOrUnsupported(bool supported, string permission, bool expected)
        => Assert.Equal(expected, NotificationText.CanSwitch(supported, permission));

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("abcd", "••••••••")]
    [InlineData(Key, "••••••••WXYZ")]
    public void Mask_ShowsTheLastFourOnly(string? key, string expected)
        => Assert.Equal(expected, NotificationText.Mask(key));

    [Theory]
    [InlineData("", true)] // clears the key
    [InlineData(Key, true)]
    [InlineData("tooshort", false)]
    [InlineData("abcdefghijklmnop with space", false)]
    [InlineData("••••••••WXYZ", false)] // the mask itself is never saved as a key
    public void KeyError_RefusesWhatIsNotAKey(string key, bool fine)
        => Assert.Equal(fine ? null : NotificationText.InvalidKeyText, NotificationText.KeyError(key));

    [Fact]
    public void AsksOnSave_NamesTheButton()
        => Assert.Equal("Allow notifications when you tap Join.", NotificationText.AsksOnSave("Join"));
}
