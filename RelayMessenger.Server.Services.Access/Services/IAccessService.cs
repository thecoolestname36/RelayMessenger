using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>The Access rules behind the controllers (everything an endpoint does, so a controller only binds, authorises and maps).</summary>
internal interface IAccessService
{
    Task<AccessMeResponse> MeAsync(string key, CancellationToken ct = default);

    Task<Outcome<AccessMeResponse>> RequestAsync(string key, uint node, AccessRequestBody body, CancellationToken ct = default);

    Task<AccessAdminOverview> OverviewAsync(CancellationToken ct = default);

    Task<Outcome<AccessAdminOverview>> ApproveAsync(uint adminNode, string key, CancellationToken ct = default);

    Task<Outcome<AccessAdminOverview>> DenyAsync(string key, CancellationToken ct = default);

    Task<Outcome<AccessAdminOverview>> RevokeAsync(string key, CancellationToken ct = default);

    Task<int> ClearRequestsAsync(CancellationToken ct = default);
}
