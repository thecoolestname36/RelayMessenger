using RelayMessenger.Server.Services.History.Storage;
using RelayMessenger.Shared;

namespace RelayMessenger.Server.Store.UnitTests;

public sealed class MemoryHistoryRepositoryTests : HistoryRepositoryContract
{
    protected override IHistoryRepository Create(int maxPackets = 50_000) => new MemoryHistoryRepository(maxPackets);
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
