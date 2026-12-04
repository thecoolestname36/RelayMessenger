namespace RelayMessenger.Client.Services;

/// <summary>
/// Tells the open app when a newer release has been published. Release builds write <c>version.json</c>; the value seen
/// at start-up is remembered, and the file is read again each time the app comes back to the foreground
/// (<see cref="CheckOnVisibleAsync"/>, from <c>relayMessenger.ui.onVisible</c> in <c>Pages/Index.razor</c>): an installed
/// app resumed on a phone, or a tab switched back to. There is no timer: a page on screen the whole time finds out when
/// it is next brought back, and a fresh load is always the newest release anyway (<c>index.html</c> is not cached).
/// Without the file (dev builds) nothing is reported.
/// </summary>
public sealed class UpdateCheckService
{
    internal const string VersionFile = "version.json";

    /// <summary>Foreground checks closer together than this are skipped (switching tabs back and forth).</summary>
    internal static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly ILogger<UpdateCheckService> _logger;
    private readonly TimeProvider _clock;
    private bool _started;
    private string? _loadedVersion;
    private DateTimeOffset? _lastCheck;

    public UpdateCheckService(HttpClient http, ILogger<UpdateCheckService> logger) : this(http, logger, TimeProvider.System) { }

    internal UpdateCheckService(HttpClient http, ILogger<UpdateCheckService> logger, TimeProvider clock)
    {
        _http = http;
        _logger = logger;
        _clock = clock;
    }

    public bool UpdateAvailable { get; private set; }

    public event Action? OnChanged;

    /// <summary>Reads the running release's version once (the baseline).</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _ = CheckAsync();
    }

    /// <summary>The app came back to the foreground: look for a newer release (at most once per <see cref="MinGap"/>).</summary>
    public Task CheckOnVisibleAsync()
    {
        if (UpdateAvailable) return Task.CompletedTask;
        if (_lastCheck is { } last && _clock.GetUtcNow() - last < MinGap) return Task.CompletedTask;
        return CheckAsync();
    }

    internal async Task CheckAsync()
    {
        _lastCheck = _clock.GetUtcNow();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{VersionFile}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}");
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await _http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return;
            var version = ParseVersion(await response.Content.ReadAsStringAsync());
            if (version == null) return;
            if (_loadedVersion == null) { _loadedVersion = version; return; }
            if (version != _loadedVersion && !UpdateAvailable)
            {
                UpdateAvailable = true;
                OnChanged?.Invoke();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Update check failed");
        }
    }

    // A static host may answer a missing file with the SPA fallback page, so anything that is not our JSON is ignored.
    internal static string? ParseVersion(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

}
