using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Access.Services;

/// <summary>Asking for approvals and answering (docs/approvals-contract.md §4): everything an endpoint does, so a controller only binds, authorises and maps.</summary>
internal interface IApprovalService
{
    // ---- Whoever is proven (key: base64) ----

    Task<Outcome<ApprovalStatus>> RequestAsync(string key, ApprovalRequestBody body, CancellationToken ct = default);

    /// <summary>Names the Broadcast side of a channel that has its yes, which then covers it. Asks for nothing, and changes nothing without a yes.</summary>
    Task<Outcome<ApprovalStatus>> NameSidesAsync(string key, ApprovalSidesBody body, CancellationToken ct = default);

    Task<Outcome<ApprovalStatusResponse>> StatusAsync(string key, ApprovalStatusRequest body, CancellationToken ct = default);

    Task<Outcome<ApprovalStatus>> WithdrawRequestAsync(string key, ApprovalBody body, CancellationToken ct = default);

    Task<Outcome<ApprovalStatus>> EndAsync(string key, ApprovalBody body, CancellationToken ct = default);

    // ---- Admin (key: the admin's) ----

    Task<ApprovalsOverview> OverviewAsync(CancellationToken ct = default);

    Task<Outcome<ApprovalsOverview>> ApproveAsync(string adminKey, ApprovalBody body, CancellationToken ct = default);

    Task<Outcome<ApprovalsOverview>> DenyAsync(string adminKey, ApprovalBody body, CancellationToken ct = default);

    Task<Outcome<ApprovalsOverview>> TakeBackAsync(string adminKey, ApprovalBody body, CancellationToken ct = default);

    /// <summary>Forgets a saved no. Who the admin is does not matter: nothing is kept.</summary>
    Task<Outcome<ApprovalsOverview>> ForgetAsync(ApprovalBody body, CancellationToken ct = default);
}
