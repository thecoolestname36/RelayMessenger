using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store.UnitTests;

public sealed class MemoryHistoryRepositoryTests : HistoryRepositoryContract
{
    protected override IHistoryRepository Create(int maxPackets = 50_000) => new MemoryHistoryRepository(maxPackets);

    [Fact]
    public async Task PastTheMostMembersOfABucket_ANewOneJoinsAnewEveryTime_AndNobodyIsPushedOut()
    {
        var (r, full, other) = (Create(), ConversationId.Channel("Open", 1), ConversationId.Channel("Quiet", 2));
        for (var i = 0; i < MemoryHistoryRepository.MaxJoined; i++) await r.JoinAsync("member " + i, [full], 100);
        Assert.Equal(new long[] { 200, 200 }, await r.JoinAsync("late", [full, other], 200));
        Assert.Equal(new long[] { 300, 200 }, await r.JoinAsync("late", [full, other], 300)); // served nothing older than now
        Assert.Equal(new long[] { 100 }, await r.JoinAsync("member 0", [full], 300));
    }
}

/// <summary>The same contract through the whole store: the HTTP client, the key check, the endpoints and the JSON.</summary>
public sealed class RemoteHistoryRepositoryTests : HistoryRepositoryContract, IDisposable
{
    private readonly List<TestStore> _stores = [];

    protected override IHistoryRepository Create(int maxPackets = 50_000)
    {
        var store = TestStore.Start("secret", maxPackets);
        _stores.Add(store);
        return store.Repository("secret");
    }

    public void Dispose() => _stores.ForEach(s => s.Dispose());
}
