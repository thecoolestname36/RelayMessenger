using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Options;

namespace RelayMessenger.Client.Services;

/// <summary>What the header location icon shows.</summary>
public enum LocationStatus
{
    /// <summary>Not sharing, and the browser has not blocked location.</summary>
    Off,
    /// <summary>Sharing, waiting for the first fix.</summary>
    Searching,
    /// <summary>Sharing with a fix and no errors.</summary>
    Active,
    /// <summary>Sharing, but the last fix or send failed.</summary>
    Error,
    /// <summary>The browser denied location permission.</summary>
    Blocked,
}

/// <summary>Whether geolocation can work on this page at all.</summary>
public enum LocationAvailability
{
    Available,
    /// <summary>Not a secure context (plain http other than localhost): the browser has no geolocation here.</summary>
    Insecure,
    /// <summary>The browser has no <c>navigator.geolocation</c>.</summary>
    NoBrowserSupport,
}

/// <summary>Wording shared by the first-run prompt and Settings → Position.</summary>
public static class LocationHelp
{
    public const string InsecureText = "Location sharing needs a secure connection (HTTPS or localhost). Open the app over HTTPS to use it.";
    public const string NoSupportText = "This browser does not support location. Try a current version of Chrome, Safari, Firefox or Edge.";
    public const string BlockedTitle = "Location is blocked for this site.";

    /// <summary>Short generic steps to allow location again; browsers never let a page re-open their own prompt once blocked.</summary>
    public static readonly string[] BlockedSteps =
    [
        "iPhone/iPad: Settings > Privacy & Security > Location Services must be on; then Safari (or the installed app) > Location > Ask or Allow.",
        "Android: tap the lock icon by the address bar > Permissions > Location > Allow (an installed app: long-press its icon > App info > Permissions).",
        "Desktop: click the lock icon by the address bar > Site settings > Location > Allow; also check the system's location setting.",
    ];

    public static string? UnavailableText(LocationAvailability a) => a switch
    {
        LocationAvailability.Insecure => InsecureText,
        LocationAvailability.NoBrowserSupport => NoSupportText,
        _ => null,
    };
}

/// <summary>
/// Shares this browser's position on the mesh, once or continuously. While sharing it watches the
/// browser location and broadcasts according to <see cref="PositionBroadcastPolicy"/> (Meshtastic
/// smart position): on the broadcast interval, and — with smart position on — as soon as we have moved
/// far enough. Lives in a service (not a view) so sharing survives tab switches.
/// </summary>
public sealed class LocationSharingService : IAsyncDisposable
{
    public const string StorageKey = "location_sharing";

    /// <summary>After a failed send, wait at least this long before trying again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly GeolocationInterop _geo;
    private readonly MessageRouterService _router;
    private readonly IStorageInterop _storage;
    private readonly ILogger<LocationSharingService> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    // One-shot wake signal for the send loop (a new fix or settings change). Replaced after it fires,
    // so no wake is ever lost to an abandoned waiter.
    private TaskCompletionSource _wake = NewWake();
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private DateTimeOffset? _lastSentAt;
    private DateTimeOffset? _lastFailureAt;
    private bool _loaded;
    // The last error came from the browser's watch (not from sending), so the next fix clears it.
    private bool _geoError;
    // "Sharing is on" is saved (Enabled) only once a fix has arrived, so a denial, an insecure page or a failed start never
    // saves it: the first-run prompt stays until sharing has really worked once, and a load never restarts a watch that fails.
    private bool _enabledSaved;

    private readonly LocationSharingOptions _options;

    // Stored in localStorage (browser preference, not mesh data). Until one is saved, the configured defaults apply
    // (appsettings "LocationSharing").
    private sealed record StoredPreference(
        bool Enabled,
        bool EverEnabled,
        int IntervalMinutes,
        bool SmartEnabled,
        int SmartMinDistanceMeters,
        int SmartMinIntervalSeconds,
        bool OptedOut = false);

    public LocationSharingService(
        GeolocationInterop geo,
        MessageRouterService router,
        IStorageInterop storage,
        ILogger<LocationSharingService> logger,
        TimeProvider? timeProvider = null,
        IOptions<LocationSharingOptions>? options = null)
    {
        _options = options?.Value ?? new LocationSharingOptions();
        Settings = _options.ToSettings();
        _geo = geo;
        _router = router;
        _storage = storage;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _router.Channels.OnChannelsChanged += OnChannelsChanged;
    }

    /// <summary>True while sharing is on but no channel carries our position (nothing can be sent).</summary>
    public bool NoPositionChannel => _router.Channels.PositionChannel is null;

    // A channel was picked for our position: do not wait out the retry delay of the failed send.
    private void OnChannelsChanged()
    {
        if (LastError == NoPositionChannelException.Text && !NoPositionChannel)
        {
            _lastFailureAt = null;
            LastError = null;
            Wake();
        }
        Raise();
    }

    public bool IsSharing { get; private set; }

    /// <summary>True once the saved preference (and the prompt dismissal) have been read.</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>True once the user has ever turned sharing on (saved), even if it is off now.</summary>
    public bool EverEnabled { get; private set; }

    /// <summary>Last browser permission state: granted, prompt, denied, unsupported, insecure, unavailable, or unknown before the first read.</summary>
    public string PermissionState { get; private set; } = "unknown";

    /// <summary>Whether this page can use geolocation at all (secure context and a browser that has it).</summary>
    public LocationAvailability Availability => PermissionState switch
    {
        "insecure" => LocationAvailability.Insecure,
        "unavailable" => LocationAvailability.NoBrowserSupport,
        _ => LocationAvailability.Available,
    };

    /// <summary>
    /// A tap on the header location icon turns sharing on: sharing is off, the site is not blocked and this browser can
    /// give a location here. Otherwise the tap re-asks a blocked browser or opens the Position settings.
    /// </summary>
    public bool TapStartsSharing => IsLoaded && Status == LocationStatus.Off && Availability == LocationAvailability.Available;

    private bool _sessionDismissed;

    /// <summary>The user turned sharing off themselves (saved). The banner stays away until they turn it on again: the header icon, the Settings switch or the banner's own Enable.</summary>
    public bool OptedOut { get; private set; }

    /// <summary>
    /// Whether the "share your location" banner shows. Nothing about it is saved except the user's own on/off choice:
    /// it shows whenever sharing is not working (off, denied, or failing) unless the user opted out (<see cref="OptedOut"/>),
    /// and "Not now" hides it for this visit only, so the next load asks again. <paramref name="attempted"/> is true
    /// once the user tapped Enable in the banner, which then stays until a first fix. Sharing that is on with no channel
    /// carrying the position (the user chose None) is their choice: the header icon and Settings → Position say so, the banner does not.
    /// </summary>
    public bool ShowPrompt(bool attempted)
    {
        if (!IsLoaded || _sessionDismissed) return false;
        if (attempted) return Status != LocationStatus.Active;
        if (IsSharing && LastError == NoPositionChannelException.Text) return false;
        return !OptedOut && Status is LocationStatus.Off or LocationStatus.Blocked or LocationStatus.Error;
    }

    public PositionBroadcastSettings Settings { get; private set; }
    public GeoPosition? LatestFix { get; private set; }
    public GeoPosition? LastSent { get; private set; }
    public DateTime? LastSentUtc => _lastSentAt?.UtcDateTime;
    public PositionSendReason LastSendReason { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>True once the browser has denied location permission; cleared by the next fix.</summary>
    public bool IsBlocked { get; private set; }

    public LocationStatus Status
        => IsBlocked ? LocationStatus.Blocked
        : !IsSharing ? LocationStatus.Off
        : LastError is not null ? LocationStatus.Error
        : LatestFix is null ? LocationStatus.Searching
        : LocationStatus.Active;

    public event Action? OnChanged;

    /// <summary>Re-reads the browser's permission (no prompt) so <see cref="IsBlocked"/> follows changes made in browser settings.</summary>
    public async Task RefreshPermissionAsync(CancellationToken ct = default)
    {
        var state = await _geo.GetPermissionStateAsync(ct).ConfigureAwait(false);
        var blocked = state == "denied" ? true : state is "granted" or "prompt" ? false : IsBlocked; // "unsupported": keep what errors told us
        var changed = state != PermissionState || blocked != IsBlocked;
        PermissionState = state;
        IsBlocked = blocked;
        if (changed) Raise();
    }

    /// <summary>
    /// Asks the browser for the location again, which shows its permission prompt unless the site is blocked for good.
    /// On success the block is cleared and, if sharing is on, the watch is restarted. Returns whether a fix was obtained.
    /// </summary>
    public async Task<bool> RetryPermissionAsync(CancellationToken ct = default)
    {
        try
        {
            var fix = await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false);
            LatestFix = fix;
            IsBlocked = false;
            LastError = null;
            _geoError = false;
            PermissionState = "granted";
            Raise();
            if (IsSharing) await StartSharingAsync(ct, resume: true).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            NoteError(ex.Message);
            await RefreshPermissionAsync(ct).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>Gets the current position and publishes it once (also resets the smart-position baseline).</summary>
    public async Task SendOnceAsync(CancellationToken ct = default)
    {
        try
        {
            var fix = await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false);
            LatestFix = fix;
            await SendAsync(fix, PositionSendReason.None, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetError(ex);
            throw;
        }
    }

    /// <summary>Starts watching the browser location and broadcasting per <see cref="Settings"/>.</summary>
    public async Task StartSharingAsync(CancellationToken ct = default) => await StartSharingAsync(ct, resume: false).ConfigureAwait(false);

    /// <param name="resume">A restart of sharing that was already on (a saved "on" at load, or a permission retry): nothing is chosen for the user then.</param>
    private async Task StartSharingAsync(CancellationToken ct, bool resume)
    {
        // Sharing that is on and failing is restarted ("Try again" in the banner): the user's channel choice stays, even "None".
        var wasSharing = IsSharing;
        // Ask the browser for the watch before anything else is awaited: when this runs from a button tap, the
        // permission prompt must be raised inside the user gesture (iOS Safari and installed PWAs insist on it).
        IsSharing = true;
        LastError = null;
        _geoError = false;
        try
        {
            await _geo.StartWatchAsync(OnFixAsync, OnWatchError).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The watch could not even start: sharing is not on, and nothing about it is saved.
            SetError(ex);
            IsSharing = false;
            await StopLoopAsync().ConfigureAwait(false);
            Raise();
            return;
        }
        if (OptedOut)
        {
            // Turning it on again clears the opt-out right away (not only at the first fix), so a denial still shows the banner
            // next load. Saved before anything else is awaited: a fix arriving meanwhile saves "on" itself (OnFixAsync), and
            // this must not overwrite that with "off", so it saves what is known now.
            OptedOut = false;
            try { await _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(Stored(_enabledSaved))).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the sharing preference failed"); }
        }
        if (!resume && !wasSharing && NoPositionChannel && _router.Channels.Configs.Count > 0)
        {
            // Enabling with no channel carrying our position would send nothing: use the primary channel (channel 0),
            // keeping its precision choice. The banner and Settings → Position say which one it is. Asked only after
            // the browser's watch was requested, so the permission prompt stays inside the user's tap.
            try { await _router.Channels.SetPositionAsync(0, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Choosing the primary channel for our position failed"); }
        }
        await StopLoopAsync().ConfigureAwait(false);

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _wake = NewWake();
            _loopCts = cts;
            _loopTask = Task.Run(() => RunLoopAsync(cts.Token));
        }
        Raise();
    }

    public async Task StopSharingAsync()
    {
        await StopLoopAsync().ConfigureAwait(false);
        try { await _geo.StopWatchAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Stopping geolocation watch failed"); }
        IsSharing = false;
        OptedOut = true;
        _enabledSaved = false;
        await PersistAsync().ConfigureAwait(false);
        Raise();
    }

    /// <summary>Applies new broadcast settings (clamped), persists them and re-evaluates immediately.</summary>
    public async Task UpdateSettingsAsync(PositionBroadcastSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Settings = settings.Normalize();
        await PersistAsync().ConfigureAwait(false);
        Wake();
        Raise();
    }

    /// <summary>
    /// Restores the persisted preference (once) and resumes sharing if it was enabled and the browser still allows it.
    /// Sharing is never switched on by itself: otherwise the banner (<see cref="ShowPrompt"/>) asks and the user taps.
    /// </summary>
    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            try { await RefreshPermissionAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading location permission failed"); }
            try
            {
                var json = await _storage.GetItemAsync(StorageKey).ConfigureAwait(false);
                if (string.IsNullOrEmpty(json)) return;
                var pref = JsonSerializer.Deserialize<StoredPreference>(json, JsonOptions);
                if (pref is null) return;
                Settings = new PositionBroadcastSettings(
                    pref.IntervalMinutes, pref.SmartEnabled, pref.SmartMinDistanceMeters, pref.SmartMinIntervalSeconds).Normalize();
                EverEnabled = pref.EverEnabled || pref.Enabled;
                OptedOut = pref.OptedOut;
                // Saved "on": resume, unless the browser would still have to ask (a one-time grant ended, or the site
                // was reset). Its own prompt must never appear without a tap, so the banner asks instead.
                if (pref.Enabled && PermissionState != "prompt")
                {
                    _enabledSaved = true;
                    await StartSharingAsync(default, resume: true).ConfigureAwait(false);
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Stored location sharing preference was unreadable");
            }
        }
        finally
        {
            IsLoaded = true;
            Raise();
        }
    }

    /// <summary>"Not now": hides the banner for this visit only. Sharing can still be turned on in Settings → Position.</summary>
    public void DismissPrompt()
    {
        _sessionDismissed = true;
        Raise();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>A new browser fix: remember it and let the loop decide whether to broadcast.</summary>
    internal async Task OnFixAsync(GeoPosition fix)
    {
        LatestFix = fix;
        if (IsBlocked) { IsBlocked = false; LastError = null; _geoError = false; }
        else if (_geoError) { LastError = null; _geoError = false; } // a fix after a timeout or unavailable error: recovered
        if (PermissionState is "prompt" or "denied") PermissionState = "granted";
        if (IsSharing && !_enabledSaved)
        {
            // The first fix: sharing really works now, so it is remembered (and the first-run prompt is done).
            _enabledSaved = true;
            EverEnabled = true;
            try { await PersistAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the sharing preference failed"); }
        }
        Wake();
        Raise();
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        lock (_gate) { _wake.TrySetResult(); }
    }

    /// <summary>Evaluates the policy now and sends if due. Returns the reason it sent (None when it did not).</summary>
    internal async Task<PositionSendReason> EvaluateAndSendAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_lastFailureAt is { } failed && now - failed < RetryDelay) return PositionSendReason.None;

        var reason = PositionBroadcastPolicy.Evaluate(LatestFix, LastSent, _lastSentAt, now, Settings);
        if (reason == PositionSendReason.None) return reason;

        try
        {
            // Interval/initial sends without a watch fix yet (e.g. sensors idle) ask for one.
            var fix = LatestFix ?? await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false);
            LatestFix = fix;
            await SendAsync(fix, reason, ct).ConfigureAwait(false);
            return reason;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastFailureAt = _time.GetUtcNow();
            SetError(ex);
            return PositionSendReason.None;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Take the wake signal before evaluating, so a fix that arrives meanwhile re-runs the loop.
                Task woken;
                lock (_gate)
                {
                    if (_wake.Task.IsCompleted) _wake = NewWake();
                    woken = _wake.Task;
                }

                await EvaluateAndSendAsync(ct).ConfigureAwait(false);

                var now = _time.GetUtcNow();
                var next = PositionBroadcastPolicy.NextCheck(LatestFix, LastSent, _lastSentAt, now, Settings);
                if (_lastFailureAt is { } failed && failed + RetryDelay > next) next = failed + RetryDelay;
                var wait = next - now;
                if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);

                // Sleep until the next deadline, or until a new fix / settings change wakes us.
                await Task.WhenAny(Task.Delay(wait, _time, ct), woken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task SendAsync(GeoPosition fix, PositionSendReason reason, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var alt = fix.Altitude is { } a && !double.IsNaN(a) ? (int?)Math.Round(a) : null;
            if (!await _router.SendPositionAsync(fix.Latitude, fix.Longitude, alt, ct).ConfigureAwait(false))
                throw new NoPositionChannelException();
            LastSent = fix;
            _lastSentAt = _time.GetUtcNow();
            _lastFailureAt = null;
            LastSendReason = reason;
            LastError = null;
        }
        finally
        {
            _sendLock.Release();
        }
        Raise();
    }

    private async Task StopLoopAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_gate)
        {
            cts = _loopCts;
            task = _loopTask;
            _loopCts = null;
            _loopTask = null;
        }
        if (cts is null) return;
        await cts.CancelAsync().ConfigureAwait(false);
        try { if (task is not null) await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        cts.Dispose();
    }

    private Task PersistAsync() => _storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(Stored(IsSharing)));

    private StoredPreference Stored(bool enabled) => new(
        enabled, EverEnabled, Settings.IntervalMinutes, Settings.SmartEnabled, Settings.SmartMinDistanceMeters, Settings.SmartMinIntervalSeconds, OptedOut);

    private void SetError(Exception ex)
    {
        if (ex is NoPositionChannelException) _logger.LogDebug("No channel shares our position");
        else _logger.LogWarning(ex, "Location sharing failed");
        _geoError = false;
        NoteError(ex.Message);
    }

    /// <summary>An error from the browser's location watch; a later fix clears it.</summary>
    private void OnWatchError(string message)
    {
        NoteError(message);
        _geoError = true;
    }

    /// <summary>Records a location error; a permission denial also marks location as blocked.</summary>
    private void NoteError(string message)
    {
        LastError = message;
        if (message.Contains("denied", StringComparison.OrdinalIgnoreCase)) IsBlocked = true;
        Raise();
    }

    private void Raise() => OnChanged?.Invoke();

    public async ValueTask DisposeAsync()
    {
        _router.Channels.OnChannelsChanged -= OnChannelsChanged;
        await StopLoopAsync().ConfigureAwait(false);
        await _geo.StopWatchAsync().ConfigureAwait(false);
    }
}

/// <summary>No channel carries our position, so nothing was sent (Settings → Position, or a channel's location button, picks one).</summary>
public sealed class NoPositionChannelException : InvalidOperationException
{
    public const string Text = "No channel shares your position";
    public NoPositionChannelException() : base(Text) { }
}
