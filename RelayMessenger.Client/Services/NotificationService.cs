using System.Text.Json;
using RelayMessenger.Client.Interops;
using RelayMessenger.Client.Services.Approvals;
using RelayMessenger.Client.Services.Notifications;
using RelayMessenger.Client.Services.RelayServices;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Client.Services;

/// <summary>
/// Push notifications per chat and for this device (docs/conversation-modes-plan.md §8): <see cref="IChatNotifications"/> over
/// <see cref="PushClient"/>. A chat notifies once an admin has approved notifications for it; then each member turns them on or off
/// for their own device. History has no part in it. It also keeps the list the service worker reads (<see cref="IChatDirectory"/>).
/// Client only: nothing is published and nothing reaches the relay or a radio. Nothing waits for HTTP except the explicit calls;
/// views follow <see cref="OnChanged"/>.
/// </summary>
public sealed class NotificationService : IChatNotifications, IDisposable
{
    /// <summary>localStorage: <c>1</c> when "Notifications on this device" was switched off.</summary>
    public const string DeviceOffKey = "notify_device_off";

    /// <summary>localStorage: JSON array of the other people's public keys (64 lower-case hex) whose DMs are muted (my own switch off).</summary>
    public const string MutedKey = "notify_muted_dms";

    private readonly IRelayServicesClient _services;
    private readonly PushClient _client;
    private readonly INotificationInterop _interop;
    private readonly ChannelService _channels;
    private readonly MeshIdentityService _identity;
    private readonly ConversationIds _ids;
    private readonly AppNavigationState _nav;
    private readonly ApprovalsClient _approvals;
    private readonly HistoryChoiceService _choices;
    private readonly IChatDirectory _directory;
    private readonly IStorageInterop _storage;
    private readonly ILogger<NotificationService> _logger;

    private readonly object _gate = new();
    private readonly List<Task> _background = [];
    private HashSet<string> _muted = new(StringComparer.Ordinal); // the other people's public keys, hex
    private bool _deviceOff;
    private bool _stateLoaded;
    private string? _sent; // what the last registration said ("" = removed); null = tell Services again
    private bool _registering, _registerAgain;
    private int _retries;      // registrations in a row the server could not take
    private bool _retryWaits;
    private string? _listed;    // the chats as the service worker last got them
    private Task? _start;
    private volatile bool _running; // StartCoreAsync got far enough: checks and registration may run

    public NotificationService(IRelayServicesClient services, PushClient client, INotificationInterop interop, ChannelService channels,
        MeshIdentityService identity, ConversationIds ids, AppNavigationState nav, ApprovalsClient approvals, HistoryChoiceService choices,
        IChatDirectory directory, IStorageInterop storage, ILogger<NotificationService> logger)
    {
        _services = services;
        _client = client;
        _interop = interop;
        _channels = channels;
        _identity = identity;
        _ids = ids;
        _nav = nav;
        _approvals = approvals;
        _choices = choices;
        _directory = directory;
        _storage = storage;
        _logger = logger;
    }

    /// <summary>The wait before the n-th retry of a registration the server could not take. Tests shorten it.</summary>
    internal Func<int, TimeSpan> RetryDelay { get; set; } = n => Backoff.Spread(TimeSpan.FromMinutes(Math.Min(60, 1 << Math.Min(n, 6))));

    /// <summary><c>RelayServices:Url</c> is set, the server sends notifications and the browser can do Web Push.</summary>
    public bool IsAvailable => _services.IsAvailable && IsSupported && IsOffered;

    /// <summary>The server sends notifications; true until it says that it does not (its Push module is off).</summary>
    public bool IsOffered { get; private set; } = true;

    /// <summary>Why this device gets no notifications although it asked for them; null when all is well.</summary>
    public string? Problem { get; private set; }

    /// <summary>The browser can do push (an iPhone is not supported yet).</summary>
    public bool IsSupported { get; private set; }

    /// <summary><c>default</c>, <c>granted</c> or <c>denied</c>.</summary>
    public string Permission { get; private set; } = "default";

    public bool DeviceEnabled => !_deviceOff;

    public event Action? OnChanged;

    // ---- Start ----

    /// <summary>Called by the shell after its first render: support and permission, taps, Services, registration. Never prompts.</summary>
    public Task StartAsync() => _services.IsAvailable ? _start ??= StartCoreAsync() : Task.CompletedTask;

    private async Task StartCoreAsync()
    {
        await LoadStateAsync().ConfigureAwait(false);
        Apply(await _interop.ReadAsync().ConfigureAwait(false));
        await _interop.ListenAsync(OpenAsync).ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        await _choices.EnsureLoadedAsync().ConfigureAwait(false);
        _channels.OnChannelsChanged += Sync;
        _identity.OnIdentityChanged += OnIdentity;
        _approvals.Changed += Sync;
        _choices.OnChanged += Sync;
        _services.OnChanged += Raise;
        _services.Reconnected += OnReconnected;
        _running = true;
        _ = _services.StartAsync();
        Background(ReadVapidKeyAsync); // whether there is anything to offer
        Sync(); // endpoints can rotate, so every load registers again
    }

    /// <summary>The app came back to the front: permission and state are read again, and the open thread's notifications are closed.</summary>
    public async Task RefreshAsync()
    {
        if (_nav.ShownThread is { } open) await CloseShownAsync(open).ConfigureAwait(false);
        if (!_services.IsAvailable || _start is not { } start) return;
        await start.ConfigureAwait(false);
        if (Apply(await _interop.ReadAsync().ConfigureAwait(false))) Raise();
        Sync();
    }

    public Task CloseShownAsync(ConversationKey thread)
    {
        ArgumentNullException.ThrowIfNull(thread);
        return _interop.CloseShownAsync(MessageTombstones.ConversationId(thread));
    }

    /// <summary>A tapped notification (or <c>#open=</c>): opens the conversation <paramref name="id"/> (<c>c:Name</c> or <c>d:node</c>); unknown ones are ignored.</summary>
    public async Task OpenAsync(string id)
    {
        if (!_services.IsAvailable || id is null) return;
        var key = MessageTombstones.KeyOf(id);
        if (key is null) return;
        if (key.Channel is { } name)
        {
            await _channels.EnsureLoadedAsync().ConfigureAwait(false);
            if (_channels.Find(name) is null) return;
        }
        _nav.OpenConversation(key);
    }

    // ---- State of one chat ----

    public ChatNotificationState GetState(string conversation)
    {
        var hidden = new ChatNotificationState(ChatNotificationAvailability.Hidden, false, ApprovalState.Unknown);
        if (!IsAvailable || !_approvals.IsOffered || !KeyedConversationId.TryParse(conversation, out var id)) return hidden;
        if (_ids.KeyOf(id) is not { } key) return hidden;
        bool mine;
        if (key.Channel is { } name) mine = _channels.Find(name)?.Notify == true;
        else
        {
            if (PeerKey(id) is not { } peer) return hidden;
            lock (_gate) { mine = !_muted.Contains(peer); }
        }
        var approval = _approvals.Get(ApprovalKinds.Notifications, key);
        var availability =
            !_services.IsReachable ? ChatNotificationAvailability.Offline
            : Permission == "denied" ? ChatNotificationAvailability.Blocked
            : approval == ApprovalState.Approved ? ChatNotificationAvailability.Enabled
            : ChatNotificationAvailability.NeedsApproval;
        return new ChatNotificationState(availability, mine, approval,
            NeedsPermission: mine && availability == ChatNotificationAvailability.Enabled && Permission == "default");
    }

    public async Task<bool> UpdateStateAsync(string conversation)
    {
        if (!_services.IsAvailable) return false;
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        await _identity.GetAsync().ConfigureAwait(false);
        await _approvals.RefreshAsync().ConfigureAwait(false);
        return KeyedConversationId.TryParse(conversation, out var id) && _ids.KeyOf(id) is { } key
            && _approvals.Get(ApprovalKinds.Notifications, key) != ApprovalState.Unknown;
    }

    // The other person's public key in a DM of ours (64 lower-case hex); null when the DM is not ours.
    private string? PeerKey(KeyedConversationId id)
        => _identity.Current is { } me && id.PeerOf(me.PublicKey) is { } peer ? Convert.ToHexStringLower(peer) : null;

    // ---- Commands ----

    public async Task SetDeviceEnabledAsync(bool enabled)
    {
        await LoadStateAsync().ConfigureAwait(false);
        if (_deviceOff == !enabled) return;
        _deviceOff = !enabled;
        await SaveAsync(DeviceOffKey, enabled ? "0" : "1").ConfigureAwait(false);
        lock (_gate) { _sent = null; }
        Raise();
        Sync();
    }

    public async Task SetMineAsync(string conversation, bool on)
    {
        if (!KeyedConversationId.TryParse(conversation, out var id) || _ids.KeyOf(id) is not { } key) return;
        if (key.Channel is { } name)
        {
            await _channels.SetNotifyAsync(name, on).ConfigureAwait(false);
            Raise();
            return;
        }
        await LoadStateAsync().ConfigureAwait(false);
        if (PeerKey(id) is not { } peer) return;
        lock (_gate) { if (!(on ? _muted.Remove(peer) : _muted.Add(peer))) return; }
        await SaveAsync(MutedKey, JsonSerializer.Serialize(_muted.Order())).ConfigureAwait(false);
        lock (_gate) { _sent = null; }
        Raise();
        Sync();
    }

    public async Task<string?> AskAdminAsync(string conversation)
    {
        if (!_services.IsAvailable || !KeyedConversationId.TryParse(conversation, out var id) || _ids.KeyOf(id) is not { } key)
            return ApprovalText.NotSaved;
        // The tap also asks for the browser permission, so an approval registers with no further tap.
        var permission = RequestPermissionAsync();
        string? error = null;
        try
        {
            await _approvals.AskAsync(ApprovalKinds.Notifications, key).ConfigureAwait(false);
            await SetMineAsync(conversation, true).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) { error = ex.Message; }
        await permission.ConfigureAwait(false);
        Raise();
        return error;
    }

    public async Task RequestPermissionAsync()
    {
        if (!_services.IsAvailable || !IsSupported) return;
        var answer = await _interop.RequestPermissionAsync().ConfigureAwait(false);
        if (SetPermission(answer)) Raise();
        Sync();
    }

    // ---- Changes ----

    private void OnReconnected()
    {
        lock (_gate) { _sent = null; }
        Background(ReadVapidKeyAsync); // the server may have been set up anew
        Sync();
    }

    // ---- Registration ----

    // What a chat's state is made of changed (its approval, the channels, who we are): the views read it again, the service
    // worker gets the chats anew, and this browser is registered for the chats switched on.
    private void Sync()
    {
        if (!_services.IsAvailable || !_running) return;
        Raise();
        Background(ListChatsAsync);
        Background(RegisterAsync);
    }

    // What the service worker needs to word a push: a channel's name, and whether this device loads the chat's history (it is
    // approved, so stored, and the load switch is on). A message not listed counts as not loaded.
    private async Task ListChatsAsync()
    {
        await _identity.GetAsync().ConfigureAwait(false);
        bool Loads(ConversationKey key) => _approvals.Get(ApprovalKinds.History, key) == ApprovalState.Approved && _choices.Loads(key);
        var chats = _channels.Configs
            .Select(c => _ids.DirectSide(c)?.ChannelId is { } id ? new ChatEntry("ch:" + id, c.Name, Loads(ConversationKey.ForChannel(c.Name))) : null)
            .OfType<ChatEntry>()
            .Concat(_approvals.StoredMessages().Where(Loads).Select(k => new ChatEntry($"dm:{k.DirectNode}", null, true)))
            .OrderBy(c => c.Key, StringComparer.Ordinal)
            .ToArray();
        var listed = JsonSerializer.Serialize(chats);
        lock (_gate)
        {
            if (listed == _listed) return;
            _listed = listed;
        }
        await _directory.SaveAsync(chats).ConfigureAwait(false);
    }

    private void OnIdentity() { lock (_gate) { _sent = null; } Sync(); }

    // The server's key, or null: it sends no notifications (404, remembered), or gave no answer now.
    private async Task<string?> ReadVapidKeyAsync()
    {
        var r = await _client.GetVapidKeyAsync().ConfigureAwait(false);
        var offered = r.Unreachable ? IsOffered : r.Status != 404;
        if (offered != IsOffered)
        {
            IsOffered = offered;
            Raise();
        }
        return r.Value?.PublicKey;
    }

    // One registration at a time, each with the state as it then is, so an older one never overwrites a newer one.
    private async Task RegisterAsync()
    {
        lock (_gate)
        {
            _registerAgain = true;
            if (_registering) return;
            _registering = true;
        }
        while (true)
        {
            lock (_gate)
            {
                if (!_registerAgain) { _registering = false; return; }
                _registerAgain = false;
            }
            try { await RegisterOnceAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogDebug(ex, "Registering for notifications failed"); }
        }
    }

    private async Task RegisterOnceAsync()
    {
        await LoadStateAsync().ConfigureAwait(false);
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        if (_deviceOff) { SetProblem(null); await RemoveAsync().ConfigureAwait(false); return; }
        if (Permission != "granted" || !IsSupported) return;

        var wanted = _channels.Configs.Where(c => c.Notify).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        string[] muted;
        lock (_gate) { muted = _muted.Order(StringComparer.Ordinal).ToArray(); }
        var me = await _identity.GetAsync().ConfigureAwait(false);
        var sent = string.Join('\n', wanted.Select(c => _ids.DirectSide(c)?.ToString()).Prepend(string.Join(',', muted)).Prepend(Convert.ToBase64String(me.PublicKey)));
        lock (_gate) { if (sent == _sent) return; }

        if (await ReadVapidKeyAsync().ConfigureAwait(false) is not { } key) { Registered(null, _services.IsReachable && IsOffered); return; }
        if (await _interop.SubscribeAsync(key).ConfigureAwait(false) is not { } subscription) { SetProblem(NotificationText.NoBrowserSubscription); return; }
        var r = await _client.SubscribeAsync(subscription, wanted, allDirects: true, muted).ConfigureAwait(false);
        Registered(r.Ok ? sent : null, !r.Ok && !r.Unreachable);
    }

    // What came of a registration. Without an answer it goes again when Services are back; one they could not take is tried again.
    private void Registered(string? sent, bool refused)
    {
        lock (_gate)
        {
            _sent = sent;
            _retries = refused ? _retries + 1 : 0;
        }
        SetProblem(refused ? NotificationText.NotRegistered : null);
        if (refused) Retry();
    }

    private void SetProblem(string? problem)
    {
        if (Problem == problem) return;
        Problem = problem;
        Raise();
    }

    private void Retry()
    {
        int attempt;
        lock (_gate)
        {
            if (_retryWaits) return;
            _retryWaits = true;
            attempt = _retries;
        }
        _ = RetryLaterAsync();
        async Task RetryLaterAsync()
        {
            await Task.Delay(RetryDelay(attempt)).ConfigureAwait(false);
            lock (_gate) { _retryWaits = false; }
            if (_running) Sync();
        }
    }

    // The device switch is off: Services forget the endpoint, then the browser drops it.
    private async Task RemoveAsync()
    {
        lock (_gate) { if (_sent == "") return; }
        if (await _interop.GetSubscriptionAsync().ConfigureAwait(false) is { } subscription)
        {
            // The browser drops it whatever Services say: a push to a dropped endpoint is refused, and they forget it then.
            await _client.UnsubscribeAsync(subscription.Endpoint).ConfigureAwait(false);
            await _interop.UnsubscribeAsync().ConfigureAwait(false);
        }
        lock (_gate) { _sent = ""; }
        Raise();
    }

    // ---- Saved state ----

    private async Task LoadStateAsync()
    {
        if (_stateLoaded) return;
        _stateLoaded = true;
        _deviceOff = await ReadAsync(DeviceOffKey).ConfigureAwait(false) == "1";
        var muted = (await ReadAsync(MutedKey).ConfigureAwait(false)) is { Length: > 0 } json ? TryRead<string[]>(json) : null;
        lock (_gate) { _muted = new HashSet<string>(muted ?? [], StringComparer.Ordinal); }
    }

    private async Task<string?> ReadAsync(string key)
    {
        try { return await _storage.GetItemAsync(key).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Reading {Key} failed", key); return null; }
    }

    private async Task SaveAsync(string key, string value)
    {
        try { await _storage.SetItemAsync(key, value).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug(ex, "Saving {Key} failed", key); }
    }

    private static T? TryRead<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    // ---- Browser ----

    // Returns true when support or permission changed.
    private bool Apply(NotificationEnv env)
    {
        var supported = env.Supported && env.Device != "ios";
        var changed = supported != IsSupported;
        IsSupported = supported;
        return SetPermission(env.Permission) || changed;
    }

    private bool SetPermission(string? answer)
    {
        var permission = answer is "granted" or "denied" ? answer : "default";
        if (permission == Permission) return false;
        Permission = permission;
        lock (_gate) { _sent = null; } // a revoked permission takes the browser's subscription with it: register from scratch
        return true;
    }

    /// <summary>For tests: completes once no check or registration is running.</summary>
    internal async Task IdleAsync()
    {
        while (true)
        {
            Task[] running;
            lock (_gate) running = _background.Where(t => !t.IsCompleted).ToArray();
            if (running.Length == 0) return;
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private void Background(Func<Task> work)
    {
        var task = GuardAsync(work);
        lock (_gate)
        {
            _background.RemoveAll(t => t.IsCompleted);
            if (!task.IsCompleted) _background.Add(task);
        }
    }

    private async Task GuardAsync(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Notification work failed"); }
    }

    private void Raise() => OnChanged?.Invoke();

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        _channels.OnChannelsChanged -= Sync;
        _identity.OnIdentityChanged -= OnIdentity;
        _approvals.Changed -= Sync;
        _choices.OnChanged -= Sync;
        _services.OnChanged -= Raise;
        _services.Reconnected -= OnReconnected;
    }
}
