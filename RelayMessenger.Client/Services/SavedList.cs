using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RelayMessenger.Client.Interops;

namespace RelayMessenger.Client.Services;

/// <summary>What the conversation list shows of one conversation. <paramref name="Id"/>: <see cref="MessageTombstones.ConversationId"/>; <paramref name="ShortName"/>: a person's name chip.</summary>
public sealed record SavedCard(string Id, string Title, string? Subtitle, long? LastMs, int Unread, string? ShortName);

/// <summary>
/// The conversation list as it was last (localStorage <c>conv_list</c>), so that a start can draw the real list at once and read the nodes and the messages, which
/// takes a phone much longer, after that. Once those are there they alone count (<see cref="ConversationService"/>). It holds the last line of each
/// conversation, so what the user deletes must leave it at once, too.
/// </summary>
public sealed class SavedList(IStorageInterop storage, ISavedRows rows, ILogger<SavedList>? logger = null)
{
    public const string StorageKey = "conv_list";
    internal const string Fields = """[["a","Cards",[["t","Id"],["t","Title"],["t","Subtitle"],["n","LastMs"],["n","Unread"],["t","ShortName"]]]]""";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private SavedCard[] _saved = [];

    /// <summary>The saved form.</summary>
    internal sealed record Saved(SavedCard[] Cards);

    /// <summary>The cards of the last visit, once <see cref="ReadAsync"/> found some; null before, and on a first visit.</summary>
    public IReadOnlyDictionary<ConversationKey, SavedCard>? Cards { get; private set; }

    /// <summary>Reads the saved list. False when there is none to draw. Never throws.</summary>
    public async Task<bool> ReadAsync()
    {
        try
        {
            if (await rows.ReadAsync(StorageKey, Fields).ConfigureAwait(false) is not { } saved) return false;
            _saved = saved.Rows(r => new SavedCard(r.Text() ?? "", r.Text() ?? "", r.Text(), r.I64OrNull(), r.I32(), r.Text()))?.ToArray() ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The saved conversation list was unreadable");
            return false;
        }
        var cards = new Dictionary<ConversationKey, SavedCard>();
        foreach (var card in _saved)
            if (MessageTombstones.KeyOf(card.Id) is { } key) cards[key] = card;
        Cards = cards.Count > 0 ? cards : null;
        return Cards is not null;
    }

    /// <summary>Saves the list when it differs from what is saved. Never throws.</summary>
    public async Task SaveAsync(SavedCard[] cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (cards.AsSpan().SequenceEqual(_saved)) return;
        try
        {
            await storage.SetItemAsync(StorageKey, JsonSerializer.Serialize(new Saved(cards), AppJson.Plain)).ConfigureAwait(false);
            _saved = cards;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "The conversation list could not be saved"); }
    }
}
