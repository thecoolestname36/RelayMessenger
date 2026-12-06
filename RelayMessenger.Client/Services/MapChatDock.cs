using Microsoft.JSInterop;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>
/// The "chat on the map" choice: the Map tab shows the conversations above the map (phones) or beside it (wide screens),
/// so you can chat while watching where everyone is. The button is not offered on iOS (the on-screen keyboard there
/// pushes the whole page up instead of covering the map), so iOS never sees the feature. The choice is saved on this
/// device (localStorage <see cref="StorageKey"/>); <see cref="AppNavigationState.MapChatDocked"/> holds it at run time.
/// </summary>
public sealed class MapChatDock(IStorageInterop storage, IJSRuntime js, AppNavigationState nav)
{
    public const string StorageKey = "map_chat_docked";
    private bool _loaded;

    /// <summary>False on iOS and iPadOS (and until <see cref="LoadAsync"/> has run): the button stays hidden.</summary>
    public bool Supported { get; private set; }

    public bool IsDocked => Supported && nav.MapChatDocked;

    public async Task LoadAsync()
    {
        if (_loaded) return;
        try
        {
            Supported = !await js.InvokeAsync<bool>("relayMessenger.ui.isIos");
            if (Supported && await storage.GetItemAsync(StorageKey) == "1") nav.SetMapChatDocked(true);
            _loaded = true;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException)
        {
            // No browser answer yet (interop not ready, storage blocked): the feature stays off until a later call
            // (the shell's start, then each time the Map tab is shown) gets one.
            Supported = false;
        }
    }

    public async Task SetDockedAsync(bool docked)
    {
        if (!Supported) return;
        nav.SetMapChatDocked(docked);
        try { await storage.SetItemAsync(StorageKey, docked ? "1" : "0"); }
        catch (Exception ex) when (ex is JSException or InvalidOperationException) { /* kept for this session only */ }
    }
}
