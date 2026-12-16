using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using RelayMessenger.Shared.Services;

namespace RelayMessenger.Server.Services.Common.Errors;

/// <summary>An input cap a firewall cannot apply: bodies over <see cref="ServicesLimits.MaxBodyBytes"/> are 413 <c>too-large</c>.</summary>
internal sealed class BodyLimitMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (context.Request.ContentLength > ServicesLimits.MaxBodyBytes)
            return ServicesProblems.Result(StatusCodes.Status413PayloadTooLarge, ServicesErrors.TooLarge).ExecuteAsync(context);
        // A chunked body has no length: the server stops reading at the limit (BadHttpRequestException → ServicesExceptionHandler).
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = ServicesLimits.MaxBodyBytes;
        return next(context);
    }
}
