using Microsoft.AspNetCore.Components.WebAssembly.Services;

namespace RelayMessenger.Client.Interops;

/// <summary>Large libraries the first screen does not need, fetched once it shows: SignalR, for the hub of Relay Services, and the XML reader, for the map's KML files.</summary>
public interface ILaterLibraries
{
    /// <summary>Completes when they are there; the first call fetches them. Whoever uses one of them waits for this first. It tries until it has them.</summary>
    Task LoadAsync();
}

/// <summary>
/// The files the project marks with <c>BlazorWebAssemblyLazyLoad</c>: .NET does not load those by itself, and code that touches a type in one of them before
/// fails. In the background right after the start, not when a page wants one: an app left open over a release would ask for a file that is gone.
/// </summary>
public sealed class LaterLibraries(LazyAssemblyLoader loader, ILogger<LaterLibraries> logger) : ILaterLibraries
{
    /// <summary>The same names as in RelayMessenger.Client.csproj (a test compares them).</summary>
    internal static readonly string[] Names =
    [
        "Microsoft.AspNetCore.Connections.Abstractions.wasm", "Microsoft.AspNetCore.Http.Connections.Client.wasm", "Microsoft.AspNetCore.Http.Connections.Common.wasm",
        "Microsoft.AspNetCore.SignalR.Client.wasm", "Microsoft.AspNetCore.SignalR.Client.Core.wasm", "Microsoft.AspNetCore.SignalR.Common.wasm",
        "Microsoft.AspNetCore.SignalR.Protocols.Json.wasm", "Microsoft.Extensions.Features.wasm", "System.Net.ServerSentEvents.wasm",
        "System.Private.Xml.wasm", "System.Private.Xml.Linq.wasm", "System.Xml.Linq.wasm", "System.Xml.ReaderWriter.wasm", "System.Xml.XDocument.wasm",
    ];

    private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(15);
    private Task? _load;

    public Task LoadAsync() => _load ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        for (var pause = TimeSpan.FromSeconds(1); ; pause = pause * 2 < MaxPause ? pause * 2 : MaxPause)
        {
            try { await loader.LoadAssembliesAsync(Names); return; }
            catch (Exception ex) { logger.LogWarning(ex, "Libraries of the app could not be fetched; tried again in {Seconds} s", (int)pause.TotalSeconds); }
            await Task.Delay(pause);
        }
    }
}
