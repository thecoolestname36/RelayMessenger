using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MQTTnet;
using RelayMessenger.Client.Services;
using RelayMessenger.Client.Services.Mesh;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Coming back to the app (and failing connects): what gets the connection going again.</summary>
public class MqttService_ResumeTests : IAsyncDisposable
{
    private enum Attempt { Connects, Fails, Hangs, ConnectsButCannotSubscribe }

    /// <summary>One mock client; the service gets a new one from the factory whenever it gives one up.</summary>
    private sealed class Fake
    {
        public Mock<IMqttClient> Mock { get; } = new();
        public bool Connected;
        public bool Disposed;
        public bool CannotSubscribe;
        public List<string> Subscribed { get; } = new();
    }

    private readonly List<Fake> _clients = new();
    private readonly Queue<Attempt> _plan = new(); // what the next connects do; Connects once it is empty
    private int _connects;
    private Func<CancellationToken, Task> _ping = _ => Task.CompletedTask;
    private int _pings;
    private readonly MqttService _service;

    public MqttService_ResumeTests()
    {
        _service = MqttServiceTestKit.Service(Create);
        // Long enough that nothing happens by itself within a test unless it shortens one of these.
        _service.MinReconnectDelay = _service.MaxReconnectDelay = _service.RateLimitedReconnectDelay = TimeSpan.FromHours(1);
    }

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private IMqttClient Create()
    {
        var fake = new Fake();
        fake.Mock.Setup(c => c.SubscribeAsync(It.IsAny<MqttClientSubscribeOptions>(), It.IsAny<CancellationToken>()))
            .Returns<MqttClientSubscribeOptions, CancellationToken>((o, _) =>
            {
                if (!fake.Connected || fake.CannotSubscribe) return Task.FromException<MqttClientSubscribeResult>(new InvalidOperationException("no subscribe"));
                fake.Subscribed.AddRange(o.TopicFilters.Select(f => f.Topic));
                return Task.FromResult<MqttClientSubscribeResult>(null!);
            });
        fake.Mock.SetupGet(c => c.IsConnected).Returns(() => fake.Connected);
        fake.Mock.Setup(c => c.ConnectAsync(It.IsAny<MqttClientOptions>(), It.IsAny<CancellationToken>()))
            .Returns<MqttClientOptions, CancellationToken>((_, _) =>
            {
                Interlocked.Increment(ref _connects);
                var what = _plan.Count > 0 ? _plan.Dequeue() : Attempt.Connects;
                if (what == Attempt.Fails) return Task.FromException<MqttClientConnectResult>(new InvalidOperationException("no"));
                // Hangs: never completes and does not watch the token, the worst a client can do.
                if (what == Attempt.Hangs) return new TaskCompletionSource<MqttClientConnectResult>().Task;
                fake.Connected = true;
                if (what == Attempt.ConnectsButCannotSubscribe)
                {
                    fake.CannotSubscribe = true;
                    _ = _service!.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult()));
                }
                return Task.FromResult(new MqttClientConnectResult());
            });
        fake.Mock.Setup(c => c.PingAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => { Interlocked.Increment(ref _pings); return _ping(ct); });
        fake.Mock.Setup(c => c.Dispose()).Callback(() => { fake.Disposed = true; fake.Connected = false; });
        _clients.Add(fake);
        return fake.Mock.Object;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "Timed out waiting.");
            await Task.Delay(10);
        }
    }

    private DateTime _now = DateTime.UtcNow;

    /// <summary>From here on the wall clock is the test's: <see cref="Awake"/> and <see cref="Asleep"/> move it.</summary>
    private void HoldTheClock() => _service.Clock = () => _now;

    /// <summary>Time passes and the page runs.</summary>
    private void Awake(int seconds)
    {
        for (; seconds > 0; seconds -= 5) { _now = _now.AddSeconds(Math.Min(5, seconds)); _service.Beat(); }
    }

    /// <summary>Time passes and nothing in the page runs, its timers neither.</summary>
    private void Asleep(int seconds) => _now = _now.AddSeconds(seconds);

    private async Task ConnectFailingAsync() => await Assert.ThrowsAnyAsync<Exception>(() => _service.ConnectAsync());

    [Fact]
    public async Task Resume_BeforeTheFirstConnect_DoesNothing()
    {
        await _service.ResumeAsync();
        await Task.Delay(100);

        Assert.Equal(0, _connects);
        Assert.Equal(0, _pings);
    }

    [Fact]
    public async Task Resume_DuringALongBackoff_ConnectsAtOnce()
    {
        _plan.Enqueue(Attempt.Fails);
        await ConnectFailingAsync();

        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        Assert.Equal(2, _connects);
    }

    [Fact]
    public async Task Resume_WhenNoDisconnectWasEverReported_Reconnects()
    {
        await _service.ConnectAsync();
        _clients[^1].Connected = false; // gone, and no DisconnectedAsync

        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        Assert.Equal(2, _connects);
    }

    [Fact]
    public async Task Resume_WithALinkHeardFromWithinHalfAMinute_IsNotPinged()
    {
        await _service.ConnectAsync();
        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult())); // the relay was just heard
        HoldTheClock();
        Awake(25); // the on-screen keyboard opening and closing "resumes" the page

        await _service.ResumeAsync();
        Assert.Equal(0, _pings);

        Awake(6);
        await _service.ResumeAsync();
        Assert.Equal(1, _pings);
    }

    [Fact]
    public async Task Resume_WithALinkThatAnswers_KeepsIt()
    {
        await _service.ConnectAsync();

        await _service.ResumeAsync();

        Assert.Equal(1, _pings);
        Assert.Single(_clients);
        Assert.Equal(1, _connects);
    }

    [Fact]
    public async Task Resume_SeveralTimesAtOnce_PingsOnce()
    {
        await _service.ConnectAsync();

        await _service.ResumeAsync();
        await _service.ResumeAsync();
        await _service.ResumeAsync();

        Assert.Equal(1, _pings);
    }

    [Fact]
    public async Task APublishTheRelayNeverConfirms_ReplacesTheDeadLink()
    {
        _service.ConfirmTimeout = TimeSpan.FromMilliseconds(50);
        await _service.ConnectAsync();
        // The link died without saying so: the packet "goes out", the relay never answers, and nothing watches the token.
        _clients[0].Mock.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<MqttClientPublishResult>().Task);
        var published = 0;
        _service.OnActivity += k => { if (k == LinkActivity.Sent) published++; };

        await Assert.ThrowsAsync<PublishUnconfirmedException>(() => _service.PublishTextAsync());

        await Eventually(() => _service.IsConnected);
        Assert.True(_clients[0].Disposed);
        Assert.Equal(2, _connects);
        Assert.Equal(0, published);
    }

    // ---- Before something is sent ----

    /// <summary>What goes out on each client: the app sends nothing twice by itself, so nothing may go into a link that is dead.</summary>
    private List<int> CountPublishes(Fake fake)
    {
        var sent = new List<int>();
        fake.Mock.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Returns(() => { lock (sent) sent.Add(sent.Count); return Task.FromResult(new MqttClientPublishResult(1, MqttClientPublishReasonCode.Success, null, [])); });
        return sent;
    }

    [Theory]
    [InlineData(25, 0)]
    [InlineData(31, 1)]
    public async Task APublish_AsksALinkFirst_ThatWasSilentForHalfAMinute(int silentSeconds, int pings)
    {
        await _service.ConnectAsync();
        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult())); // the relay was just heard
        var sent = CountPublishes(_clients[0]);
        HoldTheClock();
        Awake(silentSeconds);

        await _service.PublishTextAsync();
        Assert.Equal((pings, 1), (_pings, sent.Count));
    }

    /// <summary>The phone woke up with a socket that had died, and the user sends at once: the message waits for a link that works.</summary>
    [Fact]
    public async Task APublishOnALinkThatDiedUnnoticed_DoesNotGoIntoIt_AndTheLinkIsReplaced()
    {
        _service.PingTimeout = TimeSpan.FromMilliseconds(80);
        await _service.ConnectAsync();
        var sent = CountPublishes(_clients[0]);
        _ping = ct => Task.Delay(Timeout.Infinite, ct);

        var resumed = _service.ResumeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PublishTextAsync()); // the queue keeps it and tries again once connected
        await resumed;
        Assert.Equal(1, _pings); // the check that ran already
        Assert.Empty(sent);
        await Eventually(() => _service.IsConnected);
        Assert.True(_clients[0].Disposed);

        _ping = _ => Task.CompletedTask;
        var onTheNewOne = CountPublishes(_clients[1]);
        await _service.PublishTextAsync();
        Assert.Single(onTheNewOne);
    }

    private static MqttApplicationMessageReceivedEventArgs Heard()
        => new("c", new MqttApplicationMessageBuilder().WithTopic("msh/US/2/e/LongFast/!2").WithPayload([1]).Build(), new MQTTnet.Packets.MqttPublishPacket(), (_, _) => Task.CompletedTask);

    [Fact]
    public async Task ASlowLinkThatStillTalks_IsNotReplaced_WhileItsConfirmationIsOnTheWay()
    {
        _service.ConfirmTimeout = TimeSpan.FromMilliseconds(400);
        await _service.ConnectAsync();
        var confirmed = new TaskCompletionSource<MqttClientPublishResult>();
        _clients[0].Mock.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>())).Returns(confirmed.Task);

        var publish = _service.PublishTextAsync();
        for (var i = 0; i < 10; i++) { await Task.Delay(100); await _service.HandleIncomingAsync(Heard()); } // streamed history ahead of it
        confirmed.SetResult(new MqttClientPublishResult(1, MqttClientPublishReasonCode.Success, null, []));
        await publish;

        Assert.Single(_clients);
        Assert.Equal(1, _connects);
    }

    [Fact]
    public async Task ALinkThatTalksButNeverConfirms_IsReplacedAtTheLimit()
    {
        _service.ConfirmTimeout = TimeSpan.FromMilliseconds(400);
        _service.ConfirmLimit = TimeSpan.FromMilliseconds(800);
        await _service.ConnectAsync();
        _clients[0].Mock.Setup(c => c.PublishAsync(It.IsAny<MqttApplicationMessage>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<MqttClientPublishResult>().Task);

        var publish = _service.PublishTextAsync();
        for (var i = 0; i < 30 && !publish.IsCompleted; i++) { await Task.Delay(100); await _service.HandleIncomingAsync(Heard()); }

        await Assert.ThrowsAsync<PublishUnconfirmedException>(() => publish);
        Assert.True(_clients[0].Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resume_WithADeadLink_ReplacesTheClientAndReconnects(bool pingHangs)
    {
        _service.PingTimeout = TimeSpan.FromMilliseconds(50);
        _ping = pingHangs ? _ => new TaskCompletionSource().Task : _ => Task.FromException(new InvalidOperationException("dead"));
        await _service.ConnectAsync();
        var statuses = new List<bool>();
        _service.OnConnectionStatusChanged += statuses.Add;

        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        Assert.True(_clients[0].Disposed);
        Assert.Equal(2, _clients.Count);
        Assert.Equal(2, _connects);
        Assert.Contains(false, statuses); // waiting history requests are failed on this
        Assert.NotNull(_service.LastDisconnectedAtUtc);
    }

    [Fact]
    public async Task AFailedConnect_GetsAFreshClientForTheNextOne()
    {
        // MQTTnet can be left refusing every connect ("connect/disconnect is pending"): only a new client gets past that.
        _plan.Enqueue(Attempt.Fails);
        await ConnectFailingAsync();

        Assert.True(_clients[0].Disposed);
        Assert.Equal(2, _clients.Count);
        _clients[0].Mock.VerifyRemove(c => c.DisconnectedAsync -= It.IsAny<Func<MqttClientDisconnectedEventArgs, Task>>(), Times.Once());
        _clients[1].Mock.VerifyAdd(c => c.DisconnectedAsync += It.IsAny<Func<MqttClientDisconnectedEventArgs, Task>>(), Times.Once());
    }

    [Fact]
    public async Task AHangingConnect_IsGivenUp_AndALaterOneSucceeds()
    {
        _service.ConnectTimeout = TimeSpan.FromMilliseconds(100);
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromMilliseconds(20);
        _plan.Enqueue(Attempt.Hangs);

        // A timeout, not a cancellation: the caller cancelled nothing, and start-up must carry on and subscribe.
        await Assert.ThrowsAsync<TimeoutException>(() => _service.ConnectAsync());

        await Eventually(() => _service.IsConnected);
        Assert.False(_service.IsConnecting);
        Assert.True(_clients[0].Disposed);
    }

    [Fact]
    public async Task AfterAHungFirstConnect_TheTopicAskedForNextIsSubscribedOnTheRetry()
    {
        _service.ConnectTimeout = TimeSpan.FromMilliseconds(100);
        _service.MinReconnectDelay = _service.MaxReconnectDelay = TimeSpan.FromMilliseconds(200);
        _plan.Enqueue(Attempt.Hangs);
        // What MessageRouterService does at start: connect, carry on after a failure, then subscribe.
        try { await _service.ConnectAsync(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        await _service.SubscribeAsync("msh/US/2/e/#");

        await Eventually(() => _clients[^1].Subscribed.Contains("msh/US/2/e/#"));
        Assert.True(_service.IsConnected);
    }

    [Fact]
    public async Task ACallersOwnCancellation_StaysACancellation()
    {
        _plan.Enqueue(Attempt.Hangs);
        using var cts = new CancellationTokenSource();
        var connect = _service.ConnectAsync(cts.Token);

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect);
    }

    [Fact]
    public async Task ASubscribeFailureAfterConnecting_NeverSaysConnected()
    {
        await _service.SubscribeAsync("msh/US/2/e/#"); // kept for the connect
        _plan.Enqueue(Attempt.ConnectsButCannotSubscribe);
        var statuses = new List<bool>();
        _service.OnConnectionStatusChanged += statuses.Add;

        await ConnectFailingAsync();

        // "Connected" means subscribed: it was never announced, so there is nothing to take back.
        Assert.DoesNotContain(true, statuses);
        Assert.False(_service.IsConnected);
    }

    [Fact]
    public async Task Resume_AbandonsAnOldHangingAttempt()
    {
        _service.StaleAttemptAfter = TimeSpan.Zero;
        _plan.Enqueue(Attempt.Hangs);
        var first = _service.ConnectAsync();

        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        await Assert.ThrowsAsync<TimeoutException>(() => first);
        Assert.Equal(2, _connects);
    }

    [Fact]
    public async Task Resume_AbandonsAnOldHangingAttempt_EvenWhenTheWallClockWasSetBack()
    {
        // Time sync can step the wall clock back while an attempt hangs: it would then look younger than it is. The tick
        // count never steps back, so the attempt still counts as old.
        var now = DateTime.UtcNow;
        long ticks = 1_000;
        _service.Clock = () => now;
        _service.Ticks = () => ticks;
        _plan.Enqueue(Attempt.Hangs);
        var first = _service.ConnectAsync();

        ticks += 6_000; // six seconds passed, the wall clock still says the moment the attempt started
        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        await Assert.ThrowsAsync<TimeoutException>(() => first);
        Assert.Equal(2, _connects);
    }

    [Fact]
    public async Task Resume_PingsASilentLink_EvenWhenTheWallClockWasSetBack()
    {
        var now = DateTime.UtcNow;
        long ticks = 1_000;
        _service.Clock = () => now;
        _service.Ticks = () => ticks;
        await _service.ConnectAsync();
        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult())); // the relay was just heard

        for (var i = 0; i < 4; i++) { ticks += 10_000; _service.Beat(); } // longer than the link is trusted, and the wall clock did not move
        await _service.ResumeAsync();

        Assert.Equal(1, _pings);
    }

    [Fact]
    public async Task Resume_LeavesAFreshAttemptAlone()
    {
        _plan.Enqueue(Attempt.Hangs);
        var first = _service.ConnectAsync();

        await _service.ResumeAsync();
        await Task.Delay(100);

        Assert.False(first.IsCompleted);
        Assert.Equal(1, _connects);
    }

    [Fact]
    public async Task AThrowingStatusSubscriber_DoesNotStopTheReconnect()
    {
        _service.MinReconnectDelay = TimeSpan.FromMilliseconds(20);
        await _service.ConnectAsync();
        _clients[^1].Connected = false;
        _service.OnConnectionStatusChanged += connected => { if (!connected) throw new InvalidOperationException("subscriber"); };

        await _service.HandleDisconnectedAsync(Disconnected(MqttClientDisconnectReason.UnspecifiedError));

        await Eventually(() => _connects == 2);
    }

    [Fact]
    public async Task Resume_DoesNotCutTheRateLimitWaitShort()
    {
        await _service.ConnectAsync();
        _clients[^1].Connected = false;
        await _service.HandleDisconnectedAsync(Disconnected(MqttClientDisconnectReason.MessageRateTooHigh));

        await _service.ResumeAsync();
        await Task.Delay(200);

        Assert.Equal(1, _connects);
    }

    // ---- After a sleep ----

    /// <summary>The relay closes a session after 22.5 s without a sign of us, so asking a link that slept longer only costs time.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the page's own timer ran before the browser said that it is back
    public async Task Resume_AfterASleepTheRelayDidNotWaitFor_ReplacesTheLinkUnasked(bool timerFirst)
    {
        HoldTheClock();
        await _service.ConnectAsync();
        _ping = _ => new TaskCompletionSource().Task; // dead, and it does not say so

        Asleep(30);
        if (timerFirst) _service.Beat();
        await _service.ResumeAsync();

        await Eventually(() => _service.IsConnected);
        Assert.Equal((0, 2), (_pings, _connects));
        Assert.True(_clients[0].Disposed);
    }

    [Fact]
    public async Task Resume_AfterAShortSleep_AsksTheLink_AndKeepsIt()
    {
        HoldTheClock();
        await _service.ConnectAsync();

        Asleep(20);
        await _service.ResumeAsync();

        Assert.Equal((1, 1), (_pings, _connects));
    }

    [Fact]
    public async Task ANewLinkAfterASleep_IsNotTakenForTheOldOne()
    {
        HoldTheClock();
        await _service.ConnectAsync();
        Asleep(30);
        await _service.ResumeAsync();
        await Eventually(() => _service.IsConnected);

        await _service.ResumeAsync();

        Assert.Equal((1, 2), (_pings, _connects));
    }

    [Fact]
    public async Task ASleepWithoutALink_CostsTheNextOneNothing()
    {
        HoldTheClock();
        _plan.Enqueue(Attempt.Fails);
        await ConnectFailingAsync();
        Asleep(60);
        await _service.ResumeAsync();
        await Eventually(() => _service.IsConnected);

        await _service.ResumeAsync();

        Assert.Equal(2, _connects);
    }

    /// <summary>The user sends before the browser has said that the app is back: nothing may go into the dead link.</summary>
    [Fact]
    public async Task APublishAfterASleep_DoesNotGoIntoTheOldLink()
    {
        HoldTheClock();
        await _service.ConnectAsync();
        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult()));
        var sent = CountPublishes(_clients[0]);

        Asleep(30);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.PublishTextAsync());

        Assert.Empty(sent);
        await Eventually(() => _service.IsConnected);
        Assert.Equal((0, 2), (_pings, _connects));
    }

    // ---- Hurried attempts after a resume (the usual wait is an hour here, so only they get through) ----

    [Fact]
    public async Task AfterAResume_FailedAttemptsAreRepeatedQuickly_ThenTheUsualBackoffGoesOn()
    {
        _service.HurriedWaits = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        await _service.ConnectAsync();
        _clients[^1].Connected = false;
        for (var i = 0; i < 5; i++) _plan.Enqueue(Attempt.Fails);

        await _service.ResumeAsync();

        await Eventually(() => _connects == 5); // the first, the one at once, and one after each quick wait
        await Task.Delay(200);
        Assert.Equal(5, _connects);
    }

    [Fact]
    public async Task ALinkThatClosesRightAfterAResume_IsReplacedQuickly()
    {
        await _service.ConnectAsync();
        await _service.HandleConnectedAsync(new MqttClientConnectedEventArgs(new MqttClientConnectResult())); // just heard: trusted
        await _service.ResumeAsync();
        _clients[^1].Connected = false;

        await _service.HandleDisconnectedAsync(Disconnected(MqttClientDisconnectReason.UnspecifiedError));

        await Eventually(() => _service.IsConnected);
    }

    [Theory]
    [InlineData(false)] // no resume at all
    [InlineData(true)] // one long ago
    public async Task ALinkLostWithoutAResume_WaitsOutTheUsualBackoff(bool resumedBefore)
    {
        _service.HurriedWaits = [TimeSpan.FromMilliseconds(10)];
        HoldTheClock();
        await _service.ConnectAsync();
        if (resumedBefore) { await _service.ResumeAsync(); Awake(31); }
        _clients[^1].Connected = false;

        await _service.HandleDisconnectedAsync(Disconnected(MqttClientDisconnectReason.UnspecifiedError));
        await Task.Delay(200);

        Assert.Equal(1, _connects);
    }

    [Fact]
    public async Task AfterAResume_AHangingAttemptIsGivenUpEarly_AndEachNextOneGetsMoreTime()
    {
        _service.HurriedLimits = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)];
        _service.HurriedWaits = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        _service.ConnectTimeout = TimeSpan.FromHours(1);
        await _service.ConnectAsync();
        _clients[^1].Connected = false;
        for (var i = 0; i < 4; i++) _plan.Enqueue(Attempt.Hangs);

        await _service.ResumeAsync();

        await Eventually(() => _connects == 4);
        await Task.Delay(300);
        Assert.Equal(4, _connects); // the third after the resume has the full time
    }

    [Fact]
    public async Task AnAttemptFromJustBeforeAResume_GetsTheShortLimitToo()
    {
        _service.HurriedLimits = [TimeSpan.FromMilliseconds(50)];
        _service.ConnectTimeout = TimeSpan.FromHours(1);
        _plan.Enqueue(Attempt.Hangs);
        var first = _service.ConnectAsync();

        await _service.ResumeAsync();

        await Eventually(() => first.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => first);
        await Eventually(() => _service.IsConnected);
        Assert.Equal(2, _connects);
    }

    private static MqttClientDisconnectedEventArgs Disconnected(MqttClientDisconnectReason reason)
        => new(true, null, reason, null, null, null);
}
