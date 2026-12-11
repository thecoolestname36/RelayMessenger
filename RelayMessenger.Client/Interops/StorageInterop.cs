using System.Runtime.InteropServices.JavaScript;

namespace RelayMessenger.Client.Interops;

public interface IStorageInterop
{
    Task<string?> GetItemAsync(string key);
    Task SetItemAsync(string key, string value);
}

/// <summary>
/// The browser's localStorage, through <c>relayMessenger.storage</c> (<c>js/ui.js</c>), which "Reinstall the app" closes: the
/// import keeps the function it found first, so replacing localStorage's own would not stop it. Called directly (JSImport), not through IJSRuntime, which writes every argument as JSON again:
/// for the node database that took almost as long as building it, on the page's only thread. A failure (storage full or
/// blocked) is the <see cref="Microsoft.JSInterop.JSException"/> the rest of the app handles.
/// </summary>
public partial class StorageInterop : IStorageInterop
{
    public Task<string?> GetItemAsync(string key)
    {
        try { return Task.FromResult(GetItem(key)); }
        catch (JSException ex) { return Task.FromException<string?>(new Microsoft.JSInterop.JSException(ex.Message, ex)); }
    }

    public Task SetItemAsync(string key, string value)
    {
        try { SetItem(key, value); return Task.CompletedTask; }
        catch (JSException ex) { return Task.FromException(new Microsoft.JSInterop.JSException(ex.Message, ex)); }
    }

    [JSImport("globalThis.relayMessenger.storage.getItem")]
    private static partial string? GetItem(string key);

    [JSImport("globalThis.relayMessenger.storage.setItem")]
    private static partial void SetItem(string key, string value);
}
