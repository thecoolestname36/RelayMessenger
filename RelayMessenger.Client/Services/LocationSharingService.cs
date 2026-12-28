using System.Text.Json;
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
    /// <summary>
    /// Sharing, but the browser has no position (geolocation code 2): the device's location is off, or there is no GPS or
    /// network fix. A page cannot tell the two apart, so it reads "off or unavailable". Cleared by the next fix.
    /// </summary>
    Unavailable,
    /// <summary>The browser denied location permission.</summary>
    Blocked,
}

/// <summary>A position for a share, or the reason there is none (<see cref="Reason"/> is the sentence to show).</summary>
public sealed record ShareFixResult(GeoPosition? Fix, string? Reason)
{
    public bool Ok => Fix is not null;
    public static ShareFixResult Success(GeoPosition fix) => new(fix, null);
    public static ShareFixResult Failed(string reason) => new(null, reason);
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

/// <summary>Wording about the browser's location support and permission.</summary>
public static class LocationHelp
{
    public const string InsecureText = "Location sharing needs a secure connection (HTTPS or localhost). Open the app over HTTPS to use it.";
    public const string NoSupportText = "This browser does not support location. Try a current version of Chrome, Safari, Firefox or Edge.";
    /// <summary>
    /// The error for geolocation code 2 (no position). Must match <c>_message</c> in <c>wwwroot/js/geolocation.js</c> exactly:
    /// <see cref="LocationSharingService.Status"/> recognises it by this text.
    /// </summary>
    public const string PositionUnavailableText = "Your position is not available right now (no GPS or network location). Check that location services are on.";

    /// <summary>The error for geolocation code 3. Must match <c>_message</c> in <c>wwwroot/js/geolocation.js</c> exactly.</summary>
    public const string TimedOutText = "Timed out waiting for a location fix. Try again, or move somewhere with a clearer view of the sky.";
    /// <summary>What to tell someone whose browser blocks location (<see cref="BlockedSteps"/> says how to allow it again).</summary>
    public const string BlockedText = "Your browser blocks location for this site. Allow it in the browser's settings, then try again.";

    /// <summary>How to allow a blocked site again, for the device the page runs on (<c>relayMessenger.ui.device</c>: "ios", "android" or "desktop").</summary>
    public static string BlockedSteps(string? device) => device switch
    {
        "ios" => "iPhone or iPad: in Settings > Privacy & Security, Location Services must be on; then set Safari (or the installed app) > Location to Ask or Allow.",
        "android" => "Android: tap the icon at the left end of the address bar > Permissions > Location > Allow. For the installed app, long-press its icon > App info > Permissions.",
        _ => "Computer: click the icon at the left end of the address bar, allow Location or reset the permission, then reload the page. Also check the system's location setting.",
    };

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
/// smart position): on the broadcast interval, with smart position on as soon as we have moved far enough, and right after
/// the broadcast channel or its precision changed. The last broadcast per channel is remembered, so opening, reloading or
/// waking the app follows the same rules and does not send by itself. Lives in a service (not a view) so sharing survives tab switches.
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
    private bool _asleep; // the loop waits for its next deadline or a wake (under _gate)

    /// <summary>Tests: the loop has handled everything it was woken for and sleeps until its next deadline or wake.</summary>
    internal bool LoopAsleep { get { lock (_gate) { return _asleep && !_wake.Task.IsCompleted; } } }
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    // Our broadcasts, the newest per channel. _sent: handed to the queue (what the rules look at); _confirmed: the relay has them
    // (saved, so a reload knows). They differ while the relay is away: a reload then loses the queued one and sends again.
    private const string SentKey = "position_sent";
    private readonly Dictionary<string, SentPosition> _sent = new(), _confirmed = new();
    private Task? _sentRead;
    private DateTimeOffset? _lastSentAt;
    private DateTimeOffset _fixAt;
    /// <summary>A broadcast that is due asks for a new fix when ours is older than this (the page may have slept; a device that lies still reports none).</summary>
    internal static readonly TimeSpan MaxFixAge = TimeSpan.FromMinutes(1);
    private DateTimeOffset? _lastFailureAt;
    private bool _loaded;
    // The last error came from the browser's watch (not from sending), so the next fix clears it.
    private bool _geoError;
    // "Sharing is on" is saved (Enabled) only once a fix has arrived, so a denial, an insecure page or a failed start never
    // saves it: the first-run prompt stays until sharing has really worked once, and a load never restarts a watch that fails.
    private bool _enabledSaved;

    private readonly LocationSharingOptions _options;
    private readonly OwnLocation _own;

    // Stored in localStorage (browser preference, not mesh data). Until one is saved, the configured defaults apply
    // (appsettings "LocationSharing").
    internal sealed record StoredPreference(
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
        IOptions<LocationSharingOptions>? options = null,
        OwnLocation? ownLocation = null)
    {
        _own = ownLocation ?? new OwnLocation();
        _options = options?.Value ?? new LocationSharingOptions();
        Settings = _options.ToSettings();
        _geo = geo;
        _router = router;
        _storage = storage;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _router.OnBroadcastChanged += OnBroadcastChanged;
        _router.OnPositionConfirmed += OnConfirmed;
        _router.OnPositionNotSent += OnNotSent;
    }

    /// <summary>What became of a position the user asked for, when it did not get where it was meant to; null otherwise.</summary>
    public string? Notice { get; private set; }

    private void OnNotSent(string what)
    {
        Notice = what;
        Raise();
    }

    private Task EnsureSentReadAsync() => _sentRead ??= ReadSentAsync();

    private async Task ReadSentAsync()
    {
        try
        {
            if (await _storage.GetItemAsync(SentKey).ConfigureAwait(false) is not { Length: > 0 } json
                || JsonSerializer.Deserialize<List<SentPosition>>(json, AppJson.Plain) is not { } saved) return;
            lock (_gate)
            {
                foreach (var s in saved.Where(s => s is { Key: not null } && s.At <= _time.GetUtcNow()))
                {
                    _confirmed.TryAdd(s.Key, s);
                    if (!_sent.TryAdd(s.Key, s) || (_lastSentAt is { } at && at >= s.At)) continue;
                    (LastSent, _lastSentAt) = (s.Fix, s.At);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "The last broadcasts were unreadable"); }
    }

    private void OnConfirmed(string key, double latitude, double longitude, int bits)
    {
        string json;
        lock (_gate)
        {
            _confirmed[key] = new SentPosition(key, latitude, longitude, bits, _time.GetUtcNow());
            // A few channels at most: the oldest go first, whether or not they still exist.
            foreach (var old in _confirmed.Values.OrderByDescending(s => s.At).Skip(MaxSentChannels).ToList()) _confirmed.Remove(old.Key);
            json = JsonSerializer.Serialize(_confirmed.Values.ToList());
        }
        _ = SaveAsync();
        async Task SaveAsync()
        {
            try { await _storage.SetItemAsync(SentKey, json).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the last broadcasts failed"); }
        }
    }

    private const int MaxSentChannels = 16;

    /// <summary>
    /// The app is back in front, perhaps after the phone slept: where we are now, then the usual rules (interval, smart
    /// position). Never sends by itself just because the app was opened. Never throws.
    /// </summary>
    public async Task CheckNowAsync()
    {
        if (!IsSharing) return;
        if (IsBlocked)
        {
            // Perhaps back from the browser's settings: the watch ended with the denial, so it starts anew once location is allowed.
            try
            {
                await RefreshPermissionAsync().ConfigureAwait(false);
                if (PermissionState == "granted") await StartAsync(false, default).ConfigureAwait(false);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Checking the permission on return failed"); }
            return;
        }
        try
        {
            if (_time.GetUtcNow() - _fixAt > MaxFixAge) await OnFixAsync(await _geo.GetCurrentPositionAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception ex) { _logger.LogDebug(ex, "No new fix on return"); } // the watch reports its own errors
        Wake();
    }

    // A new broadcast channel, precision or way of sending, or an approval for it, goes out at once (the rules decide); what the pin shows changes too.
    private void OnBroadcastChanged()
    {
        if (IsSharing) Wake();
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

    private bool _sessionDismissed;

    /// <summary>The user turned sharing off themselves (saved). The banner stays away until they turn it on again: the header icon, the Settings switch or the banner's own Enable.</summary>
    public bool OptedOut { get; private set; }

    /// <summary>
    /// The thin bar under the header, or null: location does not work (red), or nothing about it was ever set up or switched off
    /// (green: it can be shared). While the user's start is under way it stays as it was, so a start that fails at once does not
    /// make the page jump. The red one's X hides it until the app is opened again; the green one's for good.
    /// </summary>
    public LocationBarState? Bar => _starting ? _barBeforeStart
        : !IsLoaded ? null
        : Signal == LocationSignal.Problem ? (_sessionDismissed ? null : new(true, LocationPin.BarText(Signal, Status, IsSharing, Availability)))
        : Signal == LocationSignal.Off && !OptedOut && !_infoDismissed && Availability == LocationAvailability.Available ? new(false, LocationPin.BarText(Signal, Status, IsSharing, Availability))
        : null;

    private LocationBarState? _barBeforeStart;
    private bool _blockedBeforeStart, _infoDismissed;
    private const string InfoDismissedKey = "location_info_dismissed";

    /// <summary>Whether the help for a blocked site shows: also while a new try is under way, for the same reason as <see cref="Bar"/>.</summary>
    public bool ShowBlockedHelp => IsBlocked || _starting && _blockedBeforeStart;

    /// <summary>A location that worked and dropped out is looked for this long before it counts as a problem (a tunnel, a weak signal).</summary>
    internal static readonly TimeSpan DropoutGrace = TimeSpan.FromMinutes(2);

    /// <summary>Whether our location works. A page cannot tell a device whose location is off from one without a signal, so a location that worked before gets <see cref="DropoutGrace"/>.</summary>
    public LocationSignal Signal
    {
        get
        {
            if (!IsSharing)
                return IsLoaded && !OptedOut && (EverEnabled || _startFailed || _router.Channels.AnySharesPosition && !_quiet) ? LocationSignal.Problem : LocationSignal.Off;
            if (IsBlocked) return LocationSignal.Problem;
            if (LastError is null) return LatestFix is null ? LocationSignal.Looking : LocationSignal.Working;
            if (LatestFix is null && LastError == LocationHelp.PositionUnavailableText) return LocationSignal.Problem;
            return _time.GetUtcNow() - _failingSince < DropoutGrace ? LocationSignal.Looking : LocationSignal.Problem;
        }
    }

    /// <summary>The channel that just started to share our position while location does not work: <c>Shared/LocationAsk</c> offers to switch it on. Null when there is nothing to ask.</summary>
    public ChannelConfig? AskFor { get; private set; }

    // The user has never tried to share their location, and let a channel share it: the pin and the bar stay as they were (grey,
    // green) until they do try. Saved once the question was asked, so "Skip" holds.
    private bool _quiet, _quietSaved;
    private const string QuietKey = "location_skipped";

    /// <summary>Call before a channel's position settings are saved, then <see cref="AskIfNeeded"/> after it (null when that failed or it shares nothing new).</summary>
    public void BeforeSharing()
    {
        if (!IsSharing && !OptedOut && Signal == LocationSignal.Off) _quiet = true;
    }

    /// <summary><paramref name="channel"/> shares our position from now on: asks whether to switch location on, when it is off or failing.</summary>
    public void AskIfNeeded(ChannelConfig? channel)
    {
        if (channel is not { SharesPosition: true } || Availability != LocationAvailability.Available || Signal is LocationSignal.Working or LocationSignal.Looking)
        {
            _quiet = _quietSaved;
            Raise();
            return;
        }
        AskFor = channel;
        if (_quiet && !_quietSaved) SaveQuiet(true);
        Raise();
    }

    private void SaveQuiet(bool quiet)
    {
        _quiet = _quietSaved = quiet;
        _ = SaveAsync();
        async Task SaveAsync()
        {
            try { await _storage.SetItemAsync(QuietKey, quiet ? "1" : "0").ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the skipped question failed"); }
        }
    }

    public void CloseAsk()
    {
        if (AskFor is null) return;
        AskFor = null;
        Raise();
    }

    public PositionBroadcastSettings Settings { get; private set; }
    public GeoPosition? LatestFix { get; private set; }
    public GeoPosition? LastSent { get; private set; }
    public DateTime? LastSentUtc => _lastSentAt?.UtcDateTime;
    public PositionSendReason LastSendReason { get; private set; }
    public string? LastError
    {
        get => _lastError;
        private set
        {
            if (value is not null && _lastError is null) _failingSince = _time.GetUtcNow();
            _lastError = value;
        }
    }
    private string? _lastError;
    private DateTimeOffset _failingSince;
    // Switched on by the user and no location yet: a failure now switches it off again, with the reason, to be tried anew.
    private bool _starting, _startFailed;
    private int _run; // counts starts and stops, so a start that was overtaken does not go on

    /// <summary>True once the browser has denied location permission; cleared by the next fix.</summary>
    public bool IsBlocked { get; private set; }

    public LocationStatus Status
        => IsBlocked ? LocationStatus.Blocked
        : !IsSharing ? LocationStatus.Off
        : LastError == LocationHelp.PositionUnavailableText ? LocationStatus.Unavailable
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
        if (blocked) ClearOwn(); // the browser no longer allows location: our own pin goes
        if (changed) Raise();
    }

    /// <summary>Gets the current position and publishes it once (also resets the smart-position baseline).</summary>
    public async Task SendOnceAsync(CancellationToken ct = default)
    {
        // Not a failure of sharing (so no error state): there is nowhere to send it.
        Notice = null;
        if (_router.Channels.BroadcastChannel is { } closed && BroadcastChannel is null) throw new InvalidOperationException(PositionChannelText.CannotWrite(closed.Name));
        if (BroadcastChannel is null)
            throw new InvalidOperationException(_router.Channels.AnySharesPosition ? PositionChannelText.NoBroadcastChannel : PositionChannelText.NoChannel);
        try
        {
            var fix = await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false);
            (LatestFix, _fixAt) = (fix, _time.GetUtcNow());
            PublishOwnLocation(fix);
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

    /// <summary>
    /// Sends where we are to <paramref name="channel"/> now, where it is the one that shares it. Does nothing while sharing is off or has no location
    /// yet, or the browser does not allow it any more. A place that is over a minute old (<see cref="MaxFixAge"/>) is not where we are: the browser
    /// is asked for a new one, and without one nothing goes out.
    /// </summary>
    public async Task SendLatestAsync(string channel, CancellationToken ct = default)
    {
        if (!IsSharing || LatestFix is null || BroadcastChannel?.Name != channel) return;
        try
        {
            if (await FreshFixAsync(ct).ConfigureAwait(false) is { } fix) await SendAsync(fix, PositionSendReason.None, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "The location was not sent"); } // the loop sends it when it is due
    }

    /// <summary>
    /// One position for a share in a DM. Reuses the sharing fix when sharing is on and it is at most <see cref="MaxFixAge"/> old;
    /// otherwise asks the browser once. Changes nothing: sharing is not switched on, nothing is saved, <see cref="LatestFix"/>,
    /// our own pin and the status are left alone, and nothing is sent. The browser call is the first await (no await precedes the
    /// ask), so a permission prompt is raised inside the tap's user gesture. An expected failure comes back as the reason to show.
    /// </summary>
    public async Task<ShareFixResult> GetShareFixAsync(CancellationToken ct = default)
    {
        if (IsSharing && LatestFix is { } known && _time.GetUtcNow() - _fixAt <= MaxFixAge) return ShareFixResult.Success(known);
        try
        {
            return ShareFixResult.Success(await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No position for a share");
            return ShareFixResult.Failed(ShareFailure(ErrorText.Of(ex)));
        }
    }

    private static string ShareFailure(string message)
        => message.Contains("denied", StringComparison.OrdinalIgnoreCase) ? LocationHelp.BlockedText
            : message.Contains("secure connection", StringComparison.OrdinalIgnoreCase) ? LocationHelp.InsecureText
            : message.Contains("no location support", StringComparison.OrdinalIgnoreCase) ? LocationHelp.NoSupportText
            : message; // already a sentence to show (unavailable, timed out)

    /// <summary>
    /// The user switches sharing on: asks the browser for the location and broadcasts per <see cref="Settings"/>. Until the first
    /// location arrives a failure (denied, unavailable, timed out) switches it off again and leaves the reason in <see cref="LastError"/>.
    /// </summary>
    public Task StartSharingAsync(CancellationToken ct = default) => StartAsync(true, ct);

    private async Task StartAsync(bool byUser, CancellationToken ct)
    {
        var run = ++_run;
        if (byUser && !_starting) (_barBeforeStart, _blockedBeforeStart) = (Bar, IsBlocked);
        _starting = byUser;
        _quiet = false; // tried: from now on a failure shows
        _startFailed = false;
        LatestFix = null;
        IsBlocked = false;
        _lastFailureAt = null;
        // Turning sharing on never switches a channel's position on: with both switches off everywhere (the operator's default or
        // the user's own choice) nothing is sent until the user turns one on; with requests only, requests are answered.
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
            _starting = false;
            if (_quietSaved) SaveQuiet(false);
            _startFailed = true;
            IsSharing = false;
            ClearOwn();
            await StopLoopAsync().ConfigureAwait(false);
            Raise();
            return;
        }
        if (_quietSaved) SaveQuiet(false); // after the browser was asked, which must come first
        if (run != _run) // refused, switched off or started anew meanwhile
        {
            if (!IsSharing) await _geo.StopWatchAsync().ConfigureAwait(false);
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
        await StopLoopAsync().ConfigureAwait(false);
        if (run != _run) return;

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
        _run++;
        _starting = _startFailed = false;
        await StopLoopAsync().ConfigureAwait(false);
        try { await _geo.StopWatchAsync().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Stopping geolocation watch failed"); }
        IsSharing = false;
        LastError = null;
        ClearOwn(); // the user turned location off: our own pin goes, including a previous fix
        OptedOut = true;
        _enabledSaved = false;
        try { await PersistAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "Saving that location is off failed"); }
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
    /// Sharing is never switched on by itself: otherwise the bar (<see cref="Bar"/>) says so and the user switches it on.
    /// </summary>
    public async Task LoadAsync()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            try { await RefreshPermissionAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading location permission failed"); }
            try { _quiet = _quietSaved = await _storage.GetItemAsync(QuietKey).ConfigureAwait(false) == "1"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading the skipped question failed"); }
            try { _infoDismissed = await _storage.GetItemAsync(InfoDismissedKey).ConfigureAwait(false) == "1"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading the dismissed bar failed"); }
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
                // was reset). Its own prompt must never appear without a tap, so the bar says it is off instead.
                if (pref.Enabled && PermissionState != "prompt")
                {
                    _enabledSaved = true;
                    await StartAsync(false, default).ConfigureAwait(false);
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

    /// <summary>The bar's X: hides the red one until the app is opened again, the green one for good (a channel that shares our position brings the red one).</summary>
    public async Task DismissBarAsync()
    {
        if (Bar is not { } bar) return;
        if (bar.Problem) _sessionDismissed = true; else _infoDismissed = true;
        _barBeforeStart = null;
        Raise();
        if (bar.Problem) return;
        try { await _storage.SetItemAsync(InfoDismissedKey, "1").ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving the dismissed bar failed"); }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { TypeInfoResolver = AppJson.Resolver, PropertyNameCaseInsensitive = true };

    /// <summary>A new browser fix: remember it and let the loop decide whether to broadcast.</summary>
    internal async Task OnFixAsync(GeoPosition fix)
    {
        LatestFix = fix;
        _fixAt = _time.GetUtcNow();
        _starting = false;
        if (IsBlocked) { IsBlocked = false; LastError = null; _geoError = false; }
        else if (_geoError) { LastError = null; _geoError = false; } // a fix after a timeout or unavailable error: recovered
        if (PermissionState is "prompt" or "denied") PermissionState = "granted";
        PublishOwnLocation(fix);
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

    /// <summary>
    /// Our own fix for the router (position replies, our requests) and the map's own pin: set on every fix while sharing is on
    /// and the browser allows it, cleared when either stops.
    /// </summary>
    private void PublishOwnLocation(GeoPosition fix)
    {
        if (!IsSharing || IsBlocked) { ClearOwn(); return; }
        var alt = fix.Altitude is { } a && !double.IsNaN(a) ? a : (double?)null;
        _own.Set(new OwnFix(fix.Latitude, fix.Longitude, alt, _time.GetUtcNow().UtcDateTime));
    }

    /// <summary>
    /// Our location is off: nothing tells it any more. A broadcast still waiting for the relay goes with it (the router drops it),
    /// so the rules forget it too: when location is on again, only what the relay has counts as sent.
    /// </summary>
    private void ClearOwn()
    {
        _own.Clear();
        lock (_gate)
        {
            _sent.Clear();
            foreach (var (key, sent) in _confirmed) _sent[key] = sent;
        }
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        lock (_gate) { _wake.TrySetResult(); }
    }

    /// <summary>The channel our position goes out to by itself: the one picked for it, the way the user sends there, while it can be written to.</summary>
    private ChannelConfig? BroadcastChannel => _router.Channels.BroadcastChannel is { } c && _router.CanSharePosition(c) ? c : null;

    /// <summary>Evaluates the policy now and sends if due. Returns the reason it sent (None when it did not).</summary>
    internal async Task<PositionSendReason> EvaluateAndSendAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (_lastFailureAt is { } failed && now - failed < RetryDelay) return PositionSendReason.None;
        if (IsBlocked) return PositionSendReason.None; // the browser allows no location any more: the last place is not told as where we are now
        if (BroadcastChannel is null) return PositionSendReason.None; // nothing to broadcast; the router answers requests from OwnLocation

        await EnsureSentReadAsync().ConfigureAwait(false);
        var reason = await DueAsync(now).ConfigureAwait(false);
        if (reason == PositionSendReason.None) return reason;

        try
        {
            // Interval/initial sends without a watch fix yet (e.g. sensors idle) ask for one.
            if (await FreshFixAsync(ct).ConfigureAwait(false) is not { } fix)
            {
                _lastFailureAt = _time.GetUtcNow(); // asked again in a moment
                return PositionSendReason.None;
            }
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

    /// <summary>Why a broadcast is due now.</summary>
    private async Task<PositionSendReason> DueAsync(DateTimeOffset now)
    {
        if (BroadcastChannel is not { } c) return PositionSendReason.None;
        var key = await _router.PositionKeyAsync(c).ConfigureAwait(false);
        lock (_gate) { return PositionBroadcastPolicy.Evaluate(LatestFix, key, PositionPrecision.WireBits(c), _sent.Values, now, Settings); }
    }

    private async Task<DateTimeOffset> NextCheckAsync(DateTimeOffset now)
    {
        if (BroadcastChannel is not { } c) return now + Settings.Interval;
        var key = await _router.PositionKeyAsync(c).ConfigureAwait(false);
        lock (_gate) { return PositionBroadcastPolicy.NextCheck(LatestFix, key, PositionPrecision.WireBits(c), _sent.Values, now, Settings); }
    }

    /// <summary>
    /// Our fix, or a new one when it is old. Null when the browser does not allow one any more or has none now, though it had one before: what is sent is
    /// stamped with the time now, so an old place would say that we are there. The first fix ever that fails throws, which the user is told.
    /// </summary>
    private async Task<GeoPosition?> FreshFixAsync(CancellationToken ct)
    {
        if (IsBlocked) return null;
        if (LatestFix is { } known && _time.GetUtcNow() - _fixAt <= MaxFixAge) return known;
        try
        {
            var fix = await _geo.GetCurrentPositionAsync(ct).ConfigureAwait(false);
            (LatestFix, _fixAt) = (fix, _time.GetUtcNow());
            _starting = false;
            PublishOwnLocation(fix);
            return fix;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && LatestFix is not null)
        {
            _logger.LogDebug(ex, "No new fix, and the last one is too old to send");
            if (ErrorText.Of(ex).Contains("denied", StringComparison.OrdinalIgnoreCase)) SetError(ex);
            return null;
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
                var next = await NextCheckAsync(now).ConfigureAwait(false);
                if (_lastFailureAt is { } failed && failed + RetryDelay > next) next = failed + RetryDelay;
                if (BroadcastChannel is null) next = now + Settings.Interval; // nothing to time; a fix or a channel change wakes the loop
                var wait = next - now;
                if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);

                // Sleep until the next deadline, or until a new fix / settings change wakes us.
                lock (_gate) { _asleep = true; }
                try { await Task.WhenAny(Task.Delay(wait, _time, ct), woken).ConfigureAwait(false); }
                finally { lock (_gate) { _asleep = false; } }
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
            await EnsureSentReadAsync().ConfigureAwait(false);
            var channel = BroadcastChannel; // noted before the send: a change meanwhile is then seen as one
            var key = channel is null ? null : await _router.PositionKeyAsync(channel).ConfigureAwait(false);
            if (!await _router.SendPositionAsync(fix.Latitude, fix.Longitude, alt, ct, byHand: reason == PositionSendReason.None).ConfigureAwait(false))
                return; // the broadcast was switched off meanwhile
            var at = _time.GetUtcNow();
            lock (_gate)
            {
                if (key is not null) _sent[key] = new SentPosition(key, fix.Latitude, fix.Longitude, PositionPrecision.WireBits(channel!), at);
                LastSent = fix;
                _lastSentAt = at;
            }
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
        _logger.LogWarning(ex, "Location sharing failed");
        _geoError = false;
        NoteError(ErrorText.Of(ex));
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
        if (message.Contains("denied", StringComparison.OrdinalIgnoreCase)) { IsBlocked = true; ClearOwn(); }
        if (_starting) _ = EndFailedStartAsync();
        Raise();
    }

    /// <summary>The user's start failed: sharing is off again (the choice to share is not taken back, so it is not an opt-out). Never throws.</summary>
    private async Task EndFailedStartAsync()
    {
        _run++;
        _starting = false;
        _startFailed = true;
        IsSharing = false;
        ClearOwn();
        // Both begin before anything is awaited, so a new start meanwhile keeps its own watch and loop. Not awaited by the
        // caller: the loop itself may be reporting the failure.
        var (watch, loop) = (_geo.StopWatchAsync(), StopLoopAsync());
        try { await watch.ConfigureAwait(false); await loop.ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Ending a failed start"); }
    }

    private void Raise() => OnChanged?.Invoke();

    public async ValueTask DisposeAsync()
    {
        _router.OnBroadcastChanged -= OnBroadcastChanged;
        _router.OnPositionConfirmed -= OnConfirmed;
        _router.OnPositionNotSent -= OnNotSent;
        _own.Clear();
        await StopLoopAsync().ConfigureAwait(false);
        await _geo.StopWatchAsync().ConfigureAwait(false);
    }
}
