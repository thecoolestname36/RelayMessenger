using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Access;

/// <summary>A key's access request (pending or denied, with its module and chat), so History and Push can put it in their statuses. Implemented by Access.</summary>
public interface IAccessRequestLookup
{
    /// <summary>The key's request, or null when it has none.</summary>
    Task<AccessRequestState?> GetAsync(string key, CancellationToken ct = default);
}
