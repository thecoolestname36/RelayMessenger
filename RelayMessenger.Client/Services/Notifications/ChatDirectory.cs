using Microsoft.JSInterop;

namespace RelayMessenger.Client.Services.Notifications;

/// <summary>
/// One chat as the service worker reads it when a push arrives (docs/conversation-modes-plan.md §8). <paramref name="Key"/>:
/// <c>ch:{channel id}</c> or <c>dm:{node number}</c>. <paramref name="Name"/>: a channel's name on this device, which the push
/// does not carry. <paramref name="Loads"/>: this device loads the chat's stored history, so the message is there when it opens.
/// </summary>
public sealed record ChatEntry(string Key, string? Name, bool Loads);

/// <summary>The list of chats the service worker reads, kept in IndexedDB.</summary>
public interface IChatDirectory
{
    /// <summary>Replaces the list. Never throws.</summary>
    Task SaveAsync(IReadOnlyList<ChatEntry> chats);
}

/// <inheritdoc cref="IChatDirectory"/>
public sealed class ChatDirectory(IJSRuntime js) : IChatDirectory
{
    public async Task SaveAsync(IReadOnlyList<ChatEntry> chats)
    {
        try { await js.InvokeVoidAsync("relayMessenger.notifications.saveChats", chats); }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException)
        {
            // Without the list a notification says "New activity" and names no channel.
        }
    }
}
