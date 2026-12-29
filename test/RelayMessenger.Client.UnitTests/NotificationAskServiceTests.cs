using Moq;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Notifications;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>The NotificationAsk popup's queue: once per chat, behind the location ask, Skip turns the chat off.</summary>
public class NotificationAskServiceTests
{
    private static readonly string Chat = TestIds.Dm(1, 2);

    private readonly Mock<IChatNotifications> _notifications = new();
    private readonly Dictionary<string, string> _store = new();
    private readonly Mock<IStorageInterop> _storage = new();
    private bool _locationOpen;
    private Action? _locationChanged;
    private ChatNotificationState _state = new(ChatNotificationAvailability.Enabled, true, ApprovalState.Approved);

    public NotificationAskServiceTests()
    {
        _storage.Setup(s => s.GetItemAsync(It.IsAny<string>())).ReturnsAsync((string k) => _store.GetValueOrDefault(k));
        _storage.Setup(s => s.SetItemAsync(It.IsAny<string>(), It.IsAny<string>())).Returns((string k, string v) => { _store[k] = v; return Task.CompletedTask; });
        _notifications.SetupGet(n => n.IsAvailable).Returns(true);
        _notifications.SetupGet(n => n.Permission).Returns("default");
        _notifications.Setup(n => n.GetState(It.IsAny<string>())).Returns(() => _state);
        _notifications.Setup(n => n.RequestPermissionAsync()).Returns(Task.CompletedTask);
    }

    private NotificationAskService Service() => new(_notifications.Object, () => _locationOpen, h => _locationChanged = h, _storage.Object);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task ItWaitsForTheLocationAsk()
    {
        _locationOpen = true;
        var service = Service();
        var raised = 0;
        service.OnChanged += () => raised++;
        service.AskOnOpenDirect(Chat, "Ann");
        await Task.Delay(100);
        Assert.Null(service.Current);

        _locationOpen = false;
        _locationChanged!();
        Assert.NotNull(service.Current);
        Assert.True(raised > 0);
    }

    [Fact]
    public async Task Allow_RequestsThePermission_AndRemembersTheChat()
    {
        var service = Service();
        service.AskOnOpenDirect(Chat, "Ann");
        await Until(() => service.Current is not null);

        await service.AllowAsync();

        _notifications.Verify(n => n.RequestPermissionAsync(), Times.Once);
        _notifications.Verify(n => n.SetMineAsync(Chat, true), Times.Once);
        Assert.Null(service.Current);
        Assert.True(service.WasAsked(Chat));
        Assert.Contains(Chat, _store[NotificationAskService.AskedKey]);
    }

    [Fact]
    public async Task Skip_TurnsTheChatOff_AndItIsNeverAskedAgain()
    {
        var service = Service();
        service.AskOnOpenDirect(Chat, "Ann");
        await Until(() => service.Current is not null);

        await service.SkipAsync();

        _notifications.Verify(n => n.SetMineAsync(Chat, false), Times.Once);
        Assert.True(service.WasAsked(Chat));
        service.AskOnOpenDirect(Chat, "Ann");
        await Task.Delay(100);
        Assert.Null(service.Current);
    }

    [Fact]
    public async Task AskedOnce_SurvivesAReload()
    {
        var first = Service();
        first.AskOnOpenDirect(Chat, "Ann");
        await Until(() => first.Current is not null);
        await first.SkipAsync();

        var reloaded = Service();
        reloaded.AskOnOpenDirect(Chat, "Ann");
        await Task.Delay(100);
        Assert.Null(reloaded.Current);
    }

    [Fact]
    public async Task OnOpeningADm_OnlyAnApprovedOne_WhilePermissionIsDefault()
    {
        _state = new ChatNotificationState(ChatNotificationAvailability.Enabled, true, ApprovalState.Approved);
        var service = Service();
        service.AskOnOpenDirect(Chat, "Ann");
        await Until(() => service.Current is not null);
        Assert.Equal(new NotificationAsk(Chat, "Ann"), service.Current);

        _notifications.SetupGet(n => n.Permission).Returns("granted");
        var other = Service();
        other.AskOnOpenDirect(TestIds.Dm(1, 3), "Bob");
        await Task.Delay(100);
        Assert.Null(other.Current);
    }

    [Theory]
    [InlineData(ChatNotificationAvailability.Hidden)]
    [InlineData(ChatNotificationAvailability.Blocked)]
    [InlineData(ChatNotificationAvailability.Offline)]
    [InlineData(ChatNotificationAvailability.NeedsApproval)]
    public async Task WhereNotificationsCannotWork_NothingIsAsked(ChatNotificationAvailability availability)
    {
        _state = _state with { Availability = availability };
        var service = Service();
        service.AskOnOpenDirect(Chat, "Ann");
        await Task.Delay(100);
        Assert.Null(service.Current);
    }
}
