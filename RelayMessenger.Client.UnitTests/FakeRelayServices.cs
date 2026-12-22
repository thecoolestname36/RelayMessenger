using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.UnitTests;

/// <summary>A scriptable <see cref="IRelayServicesClient"/>: <see cref="Handle"/> answers each call; every call is recorded.</summary>
internal sealed class FakeRelayServices : IRelayServicesClient
{
    public delegate (int Status, object? Value, string? Code) Handler(HttpMethod method, string route, object? body);

    public Handler Handle { get; set; } = (_, _, _) => (200, null, null);
    public List<(HttpMethod Method, string Route, object? Body)> Calls { get; } = [];
    public bool IsAvailable { get; set; } = true;
    public bool IsReachable { get; set; } = true;
    public ServicesState State => !IsAvailable ? ServicesState.NotSetUp : IsReachable ? ServicesState.Connected : ServicesState.Offline;
    public string Address => IsAvailable ? "services.test" : "";
    public int Reconnects;
    public string Access { get; set; } = ServicesAccess.Anonymous;
    public AccessRequestState? AccessRequest { get; set; }
    public long? EpochMs { get; set; }
    public IReadOnlyCollection<ConversationProof> Watched { get; private set; } = [];

    public event Action? OnChanged;
    public event Action? AccessChanged;
    public event Action<int>? AdminChanged;
    public event Action<string>? StatusChanged;
    public event Action? Reconnected;

    public void RaiseOnChanged() => OnChanged?.Invoke();
    public void RaiseAccessChanged() => AccessChanged?.Invoke();
    public void RaiseAdminChanged(int n) => AdminChanged?.Invoke(n);
    public void RaiseStatusChanged(string c) => StatusChanged?.Invoke(c);
    public void RaiseReconnected() => Reconnected?.Invoke();

    public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task ReconnectAsync() { Interlocked.Increment(ref Reconnects); return Task.CompletedTask; }
    public Task<string?> GetTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>("token");

    public Task WatchAsync(IReadOnlyCollection<ConversationProof> conversations, CancellationToken ct = default)
    {
        Watched = conversations;
        return Task.CompletedTask;
    }

    public Task<ServicesResult<T>> SendAsync<T>(HttpMethod method, string route, object? body = null, CancellationToken ct = default) where T : class
    {
        lock (Calls) Calls.Add((method, route, body));
        var (status, value, code) = Handle(method, route, body);
        return Task.FromResult(new ServicesResult<T>(value as T, status, code));
    }

    public Task<ServicesResult> SendAsync(HttpMethod method, string route, object? body = null, CancellationToken ct = default)
    {
        lock (Calls) Calls.Add((method, route, body));
        var (status, _, code) = Handle(method, route, body);
        return Task.FromResult(new ServicesResult(status, code));
    }

    public List<(HttpMethod Method, string Route, object? Body)> To(string route)
    {
        lock (Calls) return Calls.Where(c => c.Route == route).ToList();
    }
}
