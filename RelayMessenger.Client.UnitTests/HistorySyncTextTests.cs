using RelayMessenger.Client.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

public class HistorySyncTextTests
{
    private static readonly DateTime T0 = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Pending_IsLoading_AndAnErrorWinsOverIt()
    {
        Assert.Equal(HistorySyncState.Loading, HistorySyncText.Row(true, false, null, pending: true)!.State);
        Assert.Equal(HistorySyncState.Failed, HistorySyncText.Row(true, false, "timeout", pending: true)!.State);
    }

    [Fact]
    public void NotConnected_HasNoRow() => Assert.Null(HistorySyncText.Row(connected: false, streaming: true, lastError: "timeout"));

    [Fact]
    public void Idle_IsUpToDate_WithoutRetry()
    {
        var row = HistorySyncText.Row(true, false, null)!;
        Assert.Equal(HistorySyncState.UpToDate, row.State);
        Assert.Equal("Up to date", row.Text);
        Assert.False(row.CanRetry);
    }

    [Fact]
    public void Streaming_IsLoading_WithoutRetry()
    {
        var row = HistorySyncText.Row(true, true, null)!;
        Assert.Equal(HistorySyncState.Loading, row.State);
        Assert.Equal("Loading history…", row.Text);
        Assert.False(row.CanRetry);
    }

    [Fact]
    public void AnError_IsFailed_WithRetryAndReason()
    {
        var row = HistorySyncText.Row(true, false, "stalled")!;
        Assert.Equal(HistorySyncState.Failed, row.State);
        Assert.Equal("Couldn't load history.", row.Text);
        Assert.Equal("The server stopped sending.", row.Detail);
        Assert.True(row.CanRetry);
    }

    [Fact]
    public void ARunningStream_WinsOverAnOldError()
        => Assert.Equal(HistorySyncState.Loading, HistorySyncText.Row(true, true, "timeout")!.State);

    [Theory]
    [InlineData("timeout", "The server did not answer.")]
    [InlineData("busy", "The server is busy.")]
    [InlineData("no-relay-epoch", "The server does not offer history sync.")]
    [InlineData("something-new", "Error: something-new.")]
    [InlineData(null, "Unknown error.")]
    public void Reason_SaysWhatHappened(string? error, string expected) => Assert.Equal(expected, HistorySyncText.Reason(error));

    [Fact]
    public void Loading_ShowsOnlyAfterTheDelay()
    {
        Assert.False(HistorySyncText.LoadingShown(null, T0));
        Assert.False(HistorySyncText.LoadingShown(T0, T0.AddMilliseconds(399)));
        Assert.True(HistorySyncText.LoadingShown(T0, T0.AddMilliseconds(400)));
        Assert.True(HistorySyncText.LoadingShown(T0, T0.AddSeconds(30)));
    }
}
