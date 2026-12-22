namespace RelayMessenger.Server.Services.History.Storage;

/// <summary>The packets cannot be reached right now (the store is down, refuses us or answers nonsense). Nothing was changed for certain.</summary>
public sealed class StoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
