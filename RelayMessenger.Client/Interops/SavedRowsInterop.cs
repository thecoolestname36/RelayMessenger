using System.Runtime.InteropServices.JavaScript;
using RelayMessenger.Client.Services;

namespace RelayMessenger.Client.Interops;

/// <summary>Reads what is saved on the device as <see cref="SavedRows"/>.</summary>
public interface ISavedRows
{
    /// <summary>The saved object under a localStorage key, read by <paramref name="fields"/> (see <see cref="SavedRows"/>); null when there is none.</summary>
    Task<SavedRows?> ReadAsync(string key, string fields);
}

/// <summary><c>relayMessenger.rows</c> (<c>js/rows.js</c>). Called directly (JSImport): through IJSRuntime it would all be JSON again.</summary>
public sealed partial class SavedRowsInterop : ISavedRows
{
    public Task<SavedRows?> ReadAsync(string key, string fields)
    {
        try { return Task.FromResult(ReadItem(key, fields) ? Take() : null); }
        catch (JSException ex) { return Task.FromException<SavedRows?>(new Microsoft.JSInterop.JSException(ex.Message, ex)); }
    }

    /// <summary>The next <paramref name="count"/> saved messages in key order after <paramref name="after"/> (null = from the start), as the array <c>page</c>.</summary>
    internal static async Task<SavedRows> ReadMessagesAsync(MessageKey? after, int count, string fields)
    {
        try { await ReadMessages(after?.From ?? 0d, after?.Id ?? 0d, after is not null, count, fields); return Take(); }
        catch (JSException ex) { throw new Microsoft.JSInterop.JSException(ex.Message, ex); }
    }

    private static SavedRows Take() => new(Numbers(), Text());

    [JSImport("globalThis.relayMessenger.rows.item")]
    private static partial bool ReadItem(string key, string fields);

    [JSImport("globalThis.relayMessenger.rows.messages")]
    private static partial Task ReadMessages(double from, double id, bool after, int count, string fields);

    [JSImport("globalThis.relayMessenger.rows.numbers")]
    [return: JSMarshalAs<JSType.Array<JSType.Number>>]
    private static partial double[] Numbers();

    [JSImport("globalThis.relayMessenger.rows.text")]
    private static partial string Text();
}
