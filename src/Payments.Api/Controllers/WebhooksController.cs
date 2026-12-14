using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Payments.Api.Webhooks;

namespace Payments.Api.Controllers;

[ApiController]
[Route("api/webhooks/provider")]
public class WebhooksController(
    WebhookSignatureVerifier verifier,
    WebhookProcessor processor,
    ILogger<WebhooksController> logger) : ControllerBase
{
    [HttpPost]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        // Signature is over the exact raw bytes, so read the body ourselves before any model binding.
        using var reader = new StreamReader(Request.Body);
        var rawBody = await reader.ReadToEndAsync(ct);

        if (!verifier.IsValid(Request.Headers[WebhookSignatureVerifier.HeaderName], rawBody))
        {
            logger.LogWarning("Rejected webhook with invalid signature.");
            return Unauthorized();
        }

        ProviderWebhookEvent? evt;
        try
        {
            evt = JsonSerializer.Deserialize<ProviderWebhookEvent>(rawBody);
        }
        catch (JsonException)
        {
            return BadRequest();
        }

        if (evt is null || string.IsNullOrEmpty(evt.Id) || evt.Data is null)
        {
            return BadRequest();
        }

        var outcome = await processor.ProcessAsync(evt, ct);

        // 200 for duplicates and stale events too: they are handled, and a non-2xx would make the provider retry forever.
        return Ok(new { received = true, outcome = outcome.ToString() });
    }
}
