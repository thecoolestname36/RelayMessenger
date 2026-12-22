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

    private static HistoryStatus Status(string id, bool stored) => new(id, stored, false, stored);

    [Fact]
    public void ASlowSyncAnswer_DoesNotPutBackWhatChangedSince()
    {
        var asked = _statuses.Ask();
        _statuses.Apply(Status(Dm, stored: true)); // kept while the sync was on its way
        _statuses.Replace([Status(Dm, stored: false), Status(Other, stored: true)], asked);

        Assert.True(_statuses.All[Dm].Stored);
        Assert.True(_statuses.All[Other].Stored);
    }

    [Fact]
    public void ASlowSyncAnswer_KeepsWhatItCouldNotKnow_AndDropsWhatIsGone()
    {
        _statuses.Apply(Status(Other, stored: true));
        var asked = _statuses.Ask();
        _statuses.Apply(Status(Dm, stored: true));
        _statuses.Replace([], asked);

        Assert.Equal([Dm], _statuses.All.Keys);
    }

    [Fact]
    public async Task ASlowStatusAnswer_DoesNotPutBackWhatChangedSince()
    {
        _services.Handle = (_, _, _) =>
        {
            _statuses.Apply(Status(Dm, stored: true)); // kept while it was asked
            return (200, new HistoryStatusResponse([Status(Dm, stored: false)]), null);
        };

        Assert.True(await _statuses.FetchAsync([Dm]));

        Assert.True(_statuses.All[Dm].Stored);
    }
}
