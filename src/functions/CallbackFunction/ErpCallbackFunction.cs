using CallbackFunction.Callbacks;
using Hub.Common.Security;
using Microsoft.Azure.Functions.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace CallbackFunction;

/// <summary>
/// HTTP trigger for ERP webhooks. Anonymous at the Functions level on purpose: callers are authenticated by the HMAC signature,
/// which the handler checks before anything else.
/// </summary>
public sealed class ErpCallbackFunction(ErpCallbackHandler handler, CallbackOptions options)
{
    [Function("ErpCallback")]
    public async Task<IActionResult> RunAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "erp/callback")] HttpRequest request, CancellationToken ct)
    {
        // Never buffer more than the limit, whatever Content-Length claims.
        var buffer = new MemoryStream();
        var limited = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(limited, ct)) > 0)
        {
            buffer.Write(limited, 0, read);
            if (buffer.Length > options.MaxBodyBytes)
            {
                return Respond(request, new CallbackResult(StatusCodes.Status413PayloadTooLarge, "too_large", "Request body is too large."));
            }
        }

        var result = await handler.HandleAsync(
            buffer.ToArray(),
            request.Headers[WebhookSignature.TimestampHeader].FirstOrDefault(),
            request.Headers[WebhookSignature.SignatureHeader].FirstOrDefault(),
            request.Headers["X-Correlation-Id"].FirstOrDefault(),
            ct);
        return Respond(request, result);
    }

    private static ObjectResult Respond(HttpRequest request, CallbackResult result)
    {
        if (result.RetryAfterSeconds is { } seconds)
        {
            request.HttpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new ObjectResult(new { code = result.Code, message = result.Message }) { StatusCode = result.StatusCode };
    }
}
