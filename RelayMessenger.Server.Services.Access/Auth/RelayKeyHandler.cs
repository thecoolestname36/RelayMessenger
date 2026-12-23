using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RelayMessenger.Server.Services.Access.Options;

namespace RelayMessenger.Server.Services.Access.Auth;

/// <summary>
/// Who may ask the relay's question (docs/approvals-contract.md §3): whoever shows the shared key, <c>Authorization: Bearer
/// {Access:RelayKey}</c>, and nobody else. Compared in constant time, never logged. Only the question's route uses this scheme, and it
/// reads no identity token.
/// </summary>
internal sealed class RelayKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IOptions<AccessOptions> access)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "RelayKey";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var expected = Encoding.UTF8.GetBytes("Bearer " + access.Value.RelayKey);
        var given = Encoding.UTF8.GetBytes(Request.Headers.Authorization.ToString());
        return Task.FromResult(CryptographicOperations.FixedTimeEquals(given, expected)
            ? AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(SchemeName)), SchemeName))
            : AuthenticateResult.NoResult());
    }
}
