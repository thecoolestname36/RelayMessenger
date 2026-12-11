using Microsoft.JSInterop;

namespace RelayMessenger.Client.Interops;

public sealed record GeoPosition(double Latitude, double Longitude, double? Altitude, double? Accuracy);

/// <summary>Wrapper over <c>window.relayMessenger.geolocation</c> (browser Geolocation API).</summary>
public sealed class GeolocationInterop : IAsyncDisposable
{
    private readonly IJSRuntime _js;
    private DotNetObjectReference<WatchCallback>? _callbackRef;
    private int? _watchId;

    public GeolocationInterop(IJSRuntime js)
    {
        _js = js;
    }

    public bool IsWatching => _watchId.HasValue;

    public async Task<GeoPosition> GetCurrentPositionAsync(CancellationToken cancellationToken = default)
    {
        return await _js.InvokeAsync<GeoPosition>("relayMessenger.geolocation.getCurrentPosition", cancellationToken);
    }

    /// <summary>
    /// Geolocation permission without prompting: <c>granted</c>, <c>prompt</c>, <c>denied</c> or <c>unsupported</c>.
    /// </summary>
    public async Task<string> GetPermissionStateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _js.InvokeAsync<string>("relayMessenger.geolocation.permissionState", cancellationToken);
        }
        catch (JSException)
        {
            return "unsupported";
        }
    }

    public async Task StartWatchAsync(Func<GeoPosition, Task> onPosition, Action<string>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(onPosition);
        await StopWatchAsync();

        _callbackRef = DotNetObjectReference.Create(new WatchCallback(onPosition, onError));
        try
        {
            var id = await _js.InvokeAsync<int>("relayMessenger.geolocation.watchPosition", _callbackRef);
            if (id < 0)
            {
                // Geolocation unavailable; the error callback was already invoked.
                _callbackRef.Dispose();
                _callbackRef = null;
                return;
            }
            _watchId = id;
        }
        catch
        {
            _callbackRef?.Dispose();
            _callbackRef = null;
            throw;
        }
    }

    public async Task StopWatchAsync()
    {
        var (id, callback) = (_watchId, _callbackRef); // taken before anything is awaited: a new watch may start meanwhile
        (_watchId, _callbackRef) = (null, null);
        if (id.HasValue)
        {
            try
            {
                await _js.InvokeVoidAsync("relayMessenger.geolocation.clearWatch", id.Value);
            }
            catch (JSDisconnectedException)
            {
            }
        }
        callback?.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopWatchAsync();

    private sealed class WatchCallback(Func<GeoPosition, Task> onPosition, Action<string>? onError)
    {
        [JSInvokable]
        public Task OnPosition(double latitude, double longitude, double? altitude, double accuracy)
            => onPosition(new GeoPosition(latitude, longitude, altitude, accuracy));

        [JSInvokable]
        public void OnPositionError(string message) => onError?.Invoke(message);
    }
}
