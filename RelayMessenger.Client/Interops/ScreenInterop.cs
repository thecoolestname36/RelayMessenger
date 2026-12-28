using System.Runtime.InteropServices.JavaScript;

namespace RelayMessenger.Client.Interops;

/// <summary>When the browser has put on the screen what was drawn.</summary>
public interface IScreen
{
    /// <summary>
    /// Completes when what is drawn so far shows. .NET runs on the page's only thread: work that starts right after drawing would keep the browser from
    /// showing it. At once in a hidden page, which paints nothing. Never fails.
    /// </summary>
    Task PaintedAsync();
}

/// <summary><c>relayMessenger.ui.painted</c> (<c>js/ui.js</c>).</summary>
public sealed partial class ScreenInterop : IScreen
{
    public async Task PaintedAsync()
    {
        try { await Painted(); }
        catch (JSException) { }
    }

    [JSImport("globalThis.relayMessenger.ui.painted")]
    private static partial Task Painted();
}
