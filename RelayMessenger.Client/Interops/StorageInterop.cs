using Microsoft.JSInterop;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RelayMessenger.Client.Interops;

public interface IStorageInterop
{
    Task<string?> GetItemAsync(string key);
    Task SetItemAsync(string key, string value);
}

public class StorageInterop(IJSRuntime js) : IStorageInterop
{
    public async Task<string?> GetItemAsync(string key) => await js.InvokeAsync<string?>("localStorage.getItem", key);
    public async Task SetItemAsync(string key, string value) => await js.InvokeVoidAsync("localStorage.setItem", key, value);
}
