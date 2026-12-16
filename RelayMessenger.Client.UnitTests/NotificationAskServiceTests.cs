using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The NotificationAsk popup's queue: once per chat, behind the location ask, Skip turns the chat off.</summary>
public class NotificationAskServiceTests
{
    private const string Chat = "ch:1:0123456789abcdef:Hike";

    private readonly Mock<IChatNotifications> _notifications = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private bool _locationOpen;
    private Action? _locationChanged;
    private ChatNotificationState _state = new(ChatNotificationAvailability.CanEnable, true, false, null, false, true);

    public NotificationAskServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _notifications.SetupGet(n => n.IsAvailable).Returns(true);
        _notifications.SetupGet(n => n.Permission).Returns("default");
        _notifications.Setup(n => n.UpdateStateAsync(It.IsAny<string>())).ReturnsAsync(true);
        _notifications.Setup(n => n.GetState(It.IsAny<string>())).Returns(() => _state);
        _notifications.Setup(n => n.RequestPermissionAsync()).Returns(Task.CompletedTask);
        _notifications.Setup(n => n.EnableAsync(It.IsAny<string>())).ReturnsAsync(new ServicesResult(200));
        _notifications.Setup(n => n.AskAdminAsync(It.IsAny<string>())).ReturnsAsync(new ServicesResult(200));
    }

    private NotificationAskService Service() => new(_notifications.Object, () => _locationOpen, h => _locationChanged = h, _storage.Object);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task AfterJoin_ATrustedUser_IsAskedToAllow_WithTheKeyNotice()
    {
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);
        Assert.Equal(new NotificationAsk(Chat, "Hike", NotificationAskAction.Allow, true), service.Current);
    }

    [Fact]
    public async Task AnUntrustedUser_IsOfferedAskTheAdmin()
    {
        _state = _state with { Availability = ChatNotificationAvailability.NeedsTrust };
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);
        Assert.Equal(NotificationAskAction.AskAdmin, service.Current!.Action);
    }

    [Fact]
    public async Task AfterJoin_TheStateIsReadOnlyOnceServicesAnswered()
    {
        // Before the answer an enabled channel looks like one that needs the admin.
        var enabled = _state with { Availability = ChatNotificationAvailability.Enabled, ShowsKeyNotice = true };
        _state = _state with { Availability = ChatNotificationAvailability.NeedsTrust };
        _notifications.Setup(n => n.UpdateStateAsync(Chat)).Returns(async () => { await Task.Delay(20); _state = enabled; return true; });
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);
        Assert.Equal(new NotificationAsk(Chat, "Hike", NotificationAskAction.Allow, false), service.Current);
    }

    [Fact]
    public async Task AfterJoin_WithNoAnswer_NothingIsAsked()
    {
        _notifications.Setup(n => n.UpdateStateAsync(Chat)).ReturnsAsync(false);
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(service.Current);
        Assert.False(service.WasAsked(Chat));
    }

    [Fact]
    public async Task ADm_NeedsNoKeyNotice()
    {
        _state = _state with { ShowsKeyNotice = false };
        var service = Service();
        service.AskAfterJoin("dm:00000001:00000002", "Ann");
        await Until(() => service.Current is not null);
        Assert.False(service.Current!.ShowsKeyNotice);
    }

    [Fact]
    public async Task ItWaitsForTheLocationAsk()
    {
        _locationOpen = true;
        var service = Service();
        var raised = 0;
        service.OnChanged += () => raised++;
        service.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(service.Current);

        _locationOpen = false;
        _locationChanged!();
        Assert.NotNull(service.Current);
        Assert.True(raised > 0);
    }

    [Fact]
    public async Task Allow_RequestsThePermission_AndEnablesTheChat_AndRemembersIt()
    {
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);

        await service.AllowAsync();

        _notifications.Verify(n => n.RequestPermissionAsync(), Times.Once);
        _notifications.Verify(n => n.EnableAsync(Chat), Times.Once);
        Assert.Null(service.Current);
        Assert.True(service.WasAsked(Chat));
        Assert.Contains(Chat, _store[NotificationAskService.AskedKey]);
    }

    [Fact]
    public async Task AllowOnAskAdmin_FilesTheRequest_InsteadOfEnabling()
    {
        _state = _state with { Availability = ChatNotificationAvailability.NeedsTrust };
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);
        await service.AllowAsync();
        _notifications.Verify(n => n.AskAdminAsync(Chat), Times.Once);
        _notifications.Verify(n => n.RequestPermissionAsync(), Times.Never); // asking the admin requests it: twice would prompt twice
        _notifications.Verify(n => n.EnableAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Skip_TurnsTheChatOff_AndItIsNeverAskedAgain()
    {
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Until(() => service.Current is not null);

        await service.SkipAsync();

        _notifications.Verify(n => n.SetMineAsync(Chat, false), Times.Once);
        Assert.True(service.WasAsked(Chat));
        service.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task AskedOnce_SurvivesAReload()
    {
        var first = Service();
        first.AskAfterJoin(Chat, "Hike");
        await Until(() => first.Current is not null);
        await first.SkipAsync();

        var reloaded = Service();
        reloaded.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(reloaded.Current);
    }

    [Fact]
    public async Task OnOpeningADm_OnlyAPushEnabledOne_WhilePermissionIsDefault()
    {
        _state = new ChatNotificationState(ChatNotificationAvailability.Enabled, true, false, null, true, false);
        var service = Service();
        service.AskOnOpenDirect("dm:00000001:00000002", "Ann");
        await Until(() => service.Current is not null);
        Assert.Equal(NotificationAskAction.Allow, service.Current!.Action);

        _notifications.SetupGet(n => n.Permission).Returns("granted");
        var other = Service();
        other.AskOnOpenDirect("dm:00000001:00000003", "Bob");
        await Task.Delay(100);
        Assert.Null(other.Current);
    }

    [Fact]
    public async Task PermissionGrantedAndNothingElseNeeded_AsksNothing_JustRegisters()
    {
        _state = new ChatNotificationState(ChatNotificationAvailability.Enabled, true, false, null, true, false);
        _notifications.SetupGet(n => n.Permission).Returns("granted");
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(service.Current);
        _notifications.Verify(n => n.RequestPermissionAsync(), Times.Once);
    }

    [Theory]
    [InlineData(ChatNotificationAvailability.Hidden)]
    [InlineData(ChatNotificationAvailability.Unencrypted)]
    [InlineData(ChatNotificationAvailability.Blocked)]
    [InlineData(ChatNotificationAvailability.Offline)]
    public async Task WhereNotificationsCannotWork_NothingIsAsked(ChatNotificationAvailability availability)
    {
        _state = _state with { Availability = availability };
        var service = Service();
        service.AskAfterJoin(Chat, "Hike");
        await Task.Delay(100);
        Assert.Null(service.Current);
    }
}
