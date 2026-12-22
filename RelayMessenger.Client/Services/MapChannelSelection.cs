namespace RelayMessenger.Client.Services;

/// <summary>
/// Which channels the main map shows: a thin view over each channel's <see cref="ChannelConfig.ShowOnMap"/> flag, which lives
/// with the channel (saved in <c>mesh_channels</c>, edited in the channel editor or by the map's Channels checkboxes). All
/// channels are shown until the user turns some off; a new or joined channel starts shown, a renamed one keeps its setting,
/// and changing the broadcast channel never touches it. Our own pin and imported layers do not depend on it.
/// </summary>
public sealed class MapChannelSelection : IDisposable
{
    private readonly ChannelService _channels;
    private List<string> _shown;

    public MapChannelSelection(ChannelService channels)
    {
        _channels = channels;
        _shown = Checked.ToList();
        _channels.OnChannelRenamed += OnChannelRenamed;
        _channels.OnChannelsChanged += OnChannelsChanged;
    }

    /// <summary>
    /// Raised when which channels are shown changes (a checkbox, "Show all", a send that checks a channel, a channel added or
    /// removed), not when they are only reordered or renamed: the map refits on this.
    /// </summary>
    public event Action? OnChanged;

    /// <summary>The shown channels' names, in slot order.</summary>
    public IReadOnlyList<string> Checked => _channels.Configs.Where(c => c.ShowOnMap).Select(c => c.Name).ToList();

    public bool IsChecked(string name) => _channels.Find(name)?.ShowOnMap == true;

    /// <summary>True when at least one channel is hidden ("Show all" has something to do).</summary>
    public bool AnyUnchecked => _channels.Configs.Any(c => !c.ShowOnMap);

    /// <summary>Waits for the saved channels (and so their map flags) to load.</summary>
    public async Task LoadAsync()
    {
        await _channels.EnsureLoadedAsync().ConfigureAwait(false);
        // Loading raises no change event: start comparing from the loaded set, not the built-in defaults seen at construction.
        _shown = Checked.ToList();
    }

    public Task SetCheckedAsync(string name, bool isChecked) => _channels.SetShowOnMapAsync(name, isChecked);

    /// <summary>W3: a waypoint sent to an unchecked channel checks it, so the sender sees what they sent.</summary>
    public Task EnsureCheckedAsync(string? name) => name is null ? Task.CompletedTask : SetCheckedAsync(name, true);

    /// <summary>The "Show all" button.</summary>
    public Task ShowAllAsync() => _channels.ShowAllOnMapAsync();

    // Raised before OnChannelsChanged: the same channel under its new name is not a different one.
    private void OnChannelRenamed(string from, string to)
    {
        var i = _shown.IndexOf(from);
        if (i >= 0) _shown[i] = to;
    }

    private void OnChannelsChanged()
    {
        var now = Checked.ToList();
        var same = now.Count == _shown.Count && !now.Except(_shown).Any();
        _shown = now;
        if (!same) OnChanged?.Invoke();
    }

    public void Dispose()
    {
        _channels.OnChannelRenamed -= OnChannelRenamed;
        _channels.OnChannelsChanged -= OnChannelsChanged;
    }
}
