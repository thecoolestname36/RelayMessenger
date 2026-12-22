using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The wording of Connection → Relay Services: the status card and the Access, History and Notifications headers.</summary>
public class ServicesStatusTextTests
{
    [Theory]
    [InlineData(ServicesState.Connected, "conn-ok", "Connected", "services.test · Admin access")]
    [InlineData(ServicesState.Connecting, "conn-wait", "Connecting", "Reaching services.test…")]
    [InlineData(ServicesState.Offline, "conn-bad", "Offline", ServicesStatusText.OfflineDetail)]
    [InlineData(ServicesState.NotSetUp, "conn-off", "Not set up", ServicesStatusText.NotSetUpDetail)]
    public void TheStatusCard_SaysEachStateInTheRelaysColours(ServicesState state, string cls, string text, string detail)
    {
        var v = ServicesStatusText.Status(state, "services.test", ServicesAccess.Admin);
        Assert.Equal((cls, text, detail), (v.Class, v.Text, v.Detail));
    }

    [Fact]
    public void AccessSummary_CountsRequests_ForAnAdminOnly_AndSaysWhenItIsFromTheLastConnection()
    {
        Assert.Equal("Admin · 2 requests waiting", ServicesStatusText.AccessSummary(ServicesState.Connected, ServicesAccess.Admin, 2));
        Assert.Equal("Admin · 1 request waiting", ServicesStatusText.AccessSummary(ServicesState.Connected, ServicesAccess.Admin, 1));
        Assert.Equal("Admin", ServicesStatusText.AccessSummary(ServicesState.Connected, ServicesAccess.Admin, 0));
        Assert.Equal("Approved", ServicesStatusText.AccessSummary(ServicesState.Connected, ServicesAccess.Approved, 3));
        Assert.Equal("Approved (when last connected)", ServicesStatusText.AccessSummary(ServicesState.Offline, ServicesAccess.Approved, 0));
    }

    [Theory]
    [InlineData(ServicesAccess.Admin, "Admin")]
    [InlineData(ServicesAccess.Approved, "Approved")]
    [InlineData(ServicesAccess.Anonymous, "Anonymous")]
    public void AccessDetail_StartsWithTheLevel(string access, string level)
        => Assert.StartsWith(level + ":", ServicesStatusText.AccessDetail(access));

    [Fact]
    public void HistorySummary_IsServicesStateWhileNotAnswering_ElseTheSyncs()
    {
        var upToDate = HistorySyncText.Row(true, false, null);
        var loading = HistorySyncText.Row(true, true, null);
        Assert.Equal(NotificationText.Offline, ServicesStatusText.HistorySummary(ServicesState.Offline, upToDate));
        Assert.Equal("Waiting for Relay Services", ServicesStatusText.HistorySummary(ServicesState.Connecting, upToDate));
        Assert.Equal(HistorySyncText.UpToDate, ServicesStatusText.HistorySummary(ServicesState.Connected, upToDate));
        Assert.Equal("Syncs once the relay is connected", ServicesStatusText.HistorySummary(ServicesState.Connected, null));
        Assert.Equal("bi-cloud-slash", ServicesStatusText.HistoryIcon(ServicesState.Offline, upToDate));
        Assert.EndsWith(" app-spin", ServicesStatusText.HistoryIcon(ServicesState.Connected, loading));
    }

    [Fact]
    public void NotificationsSummary_SaysWhatThisDeviceDoes()
    {
        Assert.Equal("Not available in this browser", ServicesStatusText.NotificationsSummary(ServicesState.Connected, true, false, "default", true, false));
        Assert.Equal("Blocked in browser settings", ServicesStatusText.NotificationsSummary(ServicesState.Connected, true, true, "denied", true, false));
        Assert.Equal(NotificationText.Offline, ServicesStatusText.NotificationsSummary(ServicesState.Offline, true, true, "granted", true, false));
        Assert.Equal("On for this device", ServicesStatusText.NotificationsSummary(ServicesState.Connected, true, true, "granted", true, false));
        Assert.Equal("Off on this device", ServicesStatusText.NotificationsSummary(ServicesState.Connected, true, true, "granted", false, true));
        Assert.Equal("Not registered", ServicesStatusText.NotificationsSummary(ServicesState.Connected, true, true, "granted", true, true));
        Assert.Equal("Not offered by the server", ServicesStatusText.NotificationsSummary(ServicesState.Connected, false, false, "granted", true, false));
        Assert.Equal("bi-bell-slash", ServicesStatusText.NotificationsIcon(true, false));
    }
}
