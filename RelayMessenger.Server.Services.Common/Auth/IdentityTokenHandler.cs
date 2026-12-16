using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Auth;

/// <summary>
/// <c>Authorization: Bearer {token}</c>, or <c>access_token</c> in the query string on the hub path only (SignalR's WebSocket
/// connect cannot send headers). No token = anonymous; a bad or expired token fails (401 <c>not-proven</c> where a policy needs it).
/// </summary>
internal sealed class IdentityTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IdentityToken tokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = BearerToken();
        if (token is null) return Task.FromResult(AuthenticateResult.NoResult());
        if (!tokens.TryValidate(token, out var key, out var node)) return Task.FromResult(AuthenticateResult.Fail("The identity token is not valid or has expired."));

        var identity = new ClaimsIdentity(
            [new Claim(ServicesAuth.KeyClaim, key), new Claim(ServicesAuth.NodeClaim, node.ToString(CultureInfo.InvariantCulture))],
            Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }

    private string? BearerToken()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return header[7..].Trim();
        if (Request.Path.StartsWithSegments(ServicesHub.Path, StringComparison.OrdinalIgnoreCase))
        {
            var query = Request.Query[ServicesHub.AccessTokenQuery].ToString();
            if (query.Length > 0) return query;
        }
        return null;
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        => ServicesProblems.Result(StatusCodes.Status401Unauthorized, ServicesErrors.NotProven).ExecuteAsync(Context);

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        => ServicesProblems.Result(StatusCodes.Status403Forbidden, ServicesErrors.Forbidden).ExecuteAsync(Context);
}
