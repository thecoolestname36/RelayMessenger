using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Views;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Connection → Relay Services → Notifications, rendered for real (no browser): what the section says.</summary>
public class NotificationsSectionTests
{
    private static async Task<string> RenderAsync(bool available)
    {
        var notifications = new Mock<IChatNotifications>();
        notifications.SetupGet(n => n.IsAvailable).Returns(available); notifications.SetupGet(n => n.IsOffered).Returns(true);
        notifications.SetupGet(n => n.Permission).Returns("granted");
        notifications.SetupGet(n => n.DeviceEnabled).Returns(true);
        var services = new ServiceCollection().AddSingleton(notifications.Object).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<NotificationsSection>(ParameterView.Empty)).ToHtmlString());
    }

    [Fact]
    public async Task TheRadioNote_ShowsInTheNotificationsSection()
    {
        var html = await RenderAsync(available: true);

        Assert.Contains("data-testid=\"radio-notify-note\"", html);
        Assert.Contains("mi-router", html);
        Assert.Contains("Messages from radios", html);
        Assert.Contains("A message sent from a radio does not notify. You see it when you open the app.", html);
        // After "Which chats", the second row of the section's body.
        Assert.True(html.IndexOf("Which chats", StringComparison.Ordinal) < html.IndexOf("radio-notify-note", StringComparison.Ordinal));
        Assert.DoesNotContain("lease", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithoutWebPush_TheSectionSaysSo_AndHasNoRadioNote()
    {
        var html = await RenderAsync(available: false);
        Assert.Contains("cannot receive notifications", html);
        Assert.DoesNotContain("radio-notify-note", html);
    }
}
