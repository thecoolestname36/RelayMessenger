using RelayMessenger.Client.Services.History;
using RelayMessenger.Shared.Services;
using Xunit;

namespace RelayMessenger.Client.UnitTests;

/// <summary>Answers about a conversation can cross on their way: the one asked for last counts.</summary>
public class ConversationStatusesTests
{
    private const string Dm = "dm:a:b", Other = "dm:a:c";
    private readonly FakeRelayServices _services = new();
    private readonly ConversationStatuses _statuses;

    public ConversationStatusesTests()
        => _statuses = new ConversationStatuses(_services, ids => ids.Select(id => new ConversationProof(id)).ToArray());

    private static HistoryStatus Status(string id, bool stored) => new(id, stored);

    // A status answer, asked for now.
    private void Learn(HistoryStatus status)
    {
        var before = _services.Handle;
        _services.Handle = (_, _, _) => (200, new HistoryStatusResponse([status]), null);
        Assert.True(_statuses.FetchAsync([status.Conversation]).GetAwaiter().GetResult()); // the fake answers at once
        _services.Handle = before;
    }

    [Fact]
    public void ASlowSyncAnswer_DoesNotPutBackWhatChangedSince()
    {
        var asked = _statuses.Ask();
        Learn(Status(Dm, stored: true)); // approved while the sync was on its way
        _statuses.Replace([Status(Dm, stored: false), Status(Other, stored: true)], asked);

        Assert.True(_statuses.All[Dm].Stored);
        Assert.True(_statuses.All[Other].Stored);
    }

    [Fact]
    public void ASlowSyncAnswer_KeepsWhatItCouldNotKnow_AndDropsWhatIsGone()
    {
        Learn(Status(Other, stored: true));
        var asked = _statuses.Ask();
        Learn(Status(Dm, stored: true));
        _statuses.Replace([], asked);

        Assert.Equal([Dm], _statuses.All.Keys);
    }

    [Fact]
    public async Task ASlowStatusAnswer_DoesNotPutBackWhatChangedSince()
    {
        var calls = 0;
        _services.Handle = (_, _, _) =>
        {
            if (calls++ > 0) return (200, new HistoryStatusResponse([Status(Dm, stored: true)]), null);
            Assert.True(_statuses.FetchAsync([Dm]).GetAwaiter().GetResult()); // asked later, answered first
            return (200, new HistoryStatusResponse([Status(Dm, stored: false)]), null);
        };

        Assert.True(await _statuses.FetchAsync([Dm]));

        Assert.True(_statuses.All[Dm].Stored);
    }
}
