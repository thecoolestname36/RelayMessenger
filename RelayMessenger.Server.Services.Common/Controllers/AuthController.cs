using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using RelayMessenger.Server.Services.Common.Auth;
using RelayMessenger.Server.Services.Common.Challenges;
using RelayMessenger.Server.Services.Common.Errors;
using RelayMessenger.Server.Services.Common.Trust;
using RelayMessenger.Shared;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Controllers;

/// <summary>Challenge and token: the client proves its X25519 key and gets a short-lived bearer token (docs/relay-services-plan.md §2 Common).</summary>
[ApiController]
[AllowAnonymous]
internal sealed class AuthController(IIdentityChallenges challenges, IdentityToken tokens, ITrustedUsers trusted) : ControllerBase
{
    [HttpGet(ServicesRoutes.AuthChallenge)]
    public ActionResult<ChallengeResponse> GetChallenge() => challenges.Create();

    [HttpPost(ServicesRoutes.AuthToken)]
    public async Task<IActionResult> Token(TokenRequest request, CancellationToken ct)
    {
        var keyText = IdentityKeys.Normalize(request.Key);
        if (keyText is null) return Problem(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest);
        var publicKey = Convert.FromBase64String(keyText);
        byte[] answer;
        try { answer = Convert.FromBase64String(request.Answer); }
        catch (FormatException) { return Problem(StatusCodes.Status400BadRequest, ServicesErrors.BadRequest); }

        if (challenges.Open(request.ChallengeId) is not { } opened) return Problem(StatusCodes.Status401Unauthorized, ServicesErrors.ChallengeExpired);
        if (!RelayIdentityProof.Verify(opened.OneTimePrivateKey, publicKey, opened.Challenge, request.ChallengeId, answer))
            return Problem(StatusCodes.Status401Unauthorized, ServicesErrors.NotProven);

        // Node binding: node = crc32(key) can be brute-forced, so a second key with a trusted key's node gets no token.
        var node = MeshNodeNumber.FromPublicKey(publicKey);
        if (await trusted.GetBoundKeyAsync(node, ct) is { } bound && bound != keyText)
            return Problem(StatusCodes.Status403Forbidden, ServicesErrors.NodeBound);

        var (token, expiresAtMs) = tokens.Issue(keyText, node);
        return Ok(new TokenResponse(token, expiresAtMs, IdentityKeys.NodeText(node)));
    }

    private ObjectResult Problem(int status, string code)
    {
        var details = new ProblemDetails { Status = status };
        details.Extensions[ServicesErrors.CodeExtension] = code;
        return new ObjectResult(details) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
