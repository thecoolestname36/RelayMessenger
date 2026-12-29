using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class RefreshThrottleTests
{
    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public async Task FirstRequest_Runs_AndABurstIsMergedIntoOneMore()
    {
        var runs = 0;
        using var throttle = new RefreshThrottle(() => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, TimeSpan.FromMilliseconds(100));

        throttle.Request(); // regression: the very first request used to fault (TimeSpan overflow) and wedge the throttle
        await Until(() => runs == 1);

        for (var i = 0; i < 500; i++) throttle.Request();
        await Until(() => runs == 2);
        await Task.Delay(250);
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task TheInterval_IsAskedForEachTime_SoItCanChangeWhileHistoryStreams()
    {
        var runs = 0;
        var interval = TimeSpan.FromMinutes(5);
        using var throttle = new RefreshThrottle(() => { Interlocked.Increment(ref runs); return Task.CompletedTask; }, () => interval);
        throttle.Request();
        await Until(() => runs == 1);
        interval = TimeSpan.Zero;
        throttle.Request();
        await Until(() => runs == 2);
    }

    [Fact]
    public async Task AFailingRefresh_DoesNotStopLaterOnes()
    {
        var runs = 0;
        using var throttle = new RefreshThrottle(() =>
        {
            if (Interlocked.Increment(ref runs) == 1) throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(20));

        throttle.Request();
        await Until(() => runs == 1);
        throttle.Request();
        await Until(() => runs == 2);
    }

    [Fact]
    public async Task AfterDispose_NothingRuns()
    {
        var runs = 0;
        var throttle = new RefreshThrottle(() => { runs++; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(20));
        throttle.Dispose();
        throttle.Request();
        await Task.Delay(100);
        Assert.Equal(0, runs);
    }
}
