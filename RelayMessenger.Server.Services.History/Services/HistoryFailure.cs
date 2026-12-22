namespace RelayMessenger.Server.Services.History.Services;

/// <summary>A refusal: HTTP status, the <c>ServicesErrors</c> code and a short detail for the <c>ProblemDetails</c>.</summary>
public sealed record HistoryFailure(int Status, string Code, string Detail);
