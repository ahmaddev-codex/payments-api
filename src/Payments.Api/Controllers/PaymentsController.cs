using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Payments.Api.Contracts;
using Payments.Api.Services;

namespace Payments.Api.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentsController(PaymentService payments, IValidator<CreatePaymentRequest> validator) : ControllerBase
{
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>Create a payment. Requires an Idempotency-Key header so client retries are safe.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(PaymentResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(PaymentResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        [FromBody] CreatePaymentRequest request,
        [FromHeader(Name = IdempotencyHeader)] string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
        {
            throw new ArgumentException($"{IdempotencyHeader} header is required (max 128 characters).");
        }

        await validator.ValidateAndThrowAsync(request, ct);

        var result = await payments.CreateAsync(request, idempotencyKey, ct);
        if (result.Replayed)
        {
            Response.Headers["Idempotent-Replayed"] = "true";
        }

        return result.StatusCode == StatusCodes.Status201Created
            ? CreatedAtAction(nameof(Get), new { id = result.Body.Id }, result.Body)
            : StatusCode(result.StatusCode, result.Body);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(PaymentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<PaymentResponse> Get(Guid id, CancellationToken ct) => await payments.GetAsync(id, ct);
}
