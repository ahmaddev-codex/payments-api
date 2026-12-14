using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Payments.Api.Contracts;
using Payments.Api.Data;
using Payments.Api.Domain;
using Payments.Api.Providers;

namespace Payments.Api.Services;

public record IdempotentResult(int StatusCode, PaymentResponse Body, bool Replayed);

public class PaymentService(
    PaymentsDbContext db,
    IPaymentProvider provider,
    TimeProvider clock,
    ILogger<PaymentService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IdempotentResult> CreateAsync(CreatePaymentRequest request, string idempotencyKey, CancellationToken ct)
    {
        var requestHash = Hash(request);
        var now = clock.GetUtcNow().UtcDateTime;

        // 1. Replay: same key already completed.
        var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.Key == idempotencyKey, ct);
        if (existing is not null)
        {
            return Replay(existing, idempotencyKey, requestHash);
        }

        // 2. Claim the key and create the payment in one transaction.
        //    The primary key on IdempotencyRecord means two racing requests cannot both win.
        var payment = Payment.Create(request.AccountId, request.AmountMinor, request.Currency, now);
        var record = new IdempotencyRecord
        {
            Key = idempotencyKey,
            RequestHash = requestHash,
            PaymentId = payment.Id,
            CreatedAt = now
        };

        db.Payments.Add(payment);
        db.IdempotencyRecords.Add(record);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (PaymentsDbContext.IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            var winner = await db.IdempotencyRecords.AsNoTracking().SingleAsync(r => r.Key == idempotencyKey, ct);
            return Replay(winner, idempotencyKey, requestHash);
        }

        // 3. Call the provider outside the DB transaction. Our reference is their idempotency key,
        //    so the resilience pipeline can retry safely.
        try
        {
            var charge = await provider.CreateChargeAsync(
                new ProviderChargeRequest(payment.Reference, payment.AmountMinor, payment.Currency, request.Description), ct);

            payment.AttachProviderId(charge.Id);
            if (ProviderStatusMap.ToPaymentStatus(charge.Status) is { } status)
            {
                payment.TryTransition(status, clock.GetUtcNow().UtcDateTime);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // We don't know if the provider created the charge. Leave it Pending:
            // the webhook or the reconciliation job will settle it. Never guess.
            logger.LogWarning(ex, "Provider call failed for payment {Reference}. Leaving as Pending for reconciliation.", payment.Reference);
        }

        // 4. Store the response for replays and queue an event, atomically.
        var response = ToResponse(payment);
        var statusCode = payment.Status == PaymentStatus.Pending ? StatusCodes.Status202Accepted : StatusCodes.Status201Created;

        record.ResponseStatusCode = statusCode;
        record.ResponseBody = JsonSerializer.Serialize(response, Json);
        db.OutboxMessages.Add(new OutboxMessage
        {
            Type = "payment.created",
            Payload = JsonSerializer.Serialize(new { payment.Id, payment.Reference, Status = payment.Status.ToString() }, Json),
            OccurredAt = clock.GetUtcNow().UtcDateTime
        });

        await db.SaveChangesAsync(ct);
        return new IdempotentResult(statusCode, response, Replayed: false);
    }

    public async Task<PaymentResponse> GetAsync(Guid id, CancellationToken ct)
    {
        var payment = await db.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct)
                      ?? throw new NotFoundException($"Payment {id} not found.");
        return ToResponse(payment);
    }

    private static IdempotentResult Replay(IdempotencyRecord record, string key, string requestHash)
    {
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(record.RequestHash), Encoding.UTF8.GetBytes(requestHash)))
        {
            throw new IdempotencyKeyReusedException(key);
        }

        if (!record.IsComplete)
        {
            throw new IdempotencyRequestInProgressException(key);
        }

        var body = JsonSerializer.Deserialize<PaymentResponse>(record.ResponseBody!, Json)!;
        return new IdempotentResult(record.ResponseStatusCode!.Value, body, Replayed: true);
    }

    internal static string Hash(CreatePaymentRequest request)
    {
        var normalised = request with { Currency = request.Currency.ToUpperInvariant() };
        var bytes = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalised, Json));
        return Convert.ToHexString(bytes);
    }

    internal static PaymentResponse ToResponse(Payment p) =>
        new(p.Id, p.Reference, p.AccountId, p.AmountMinor, p.Currency, p.Status.ToString(), p.CreatedAt);
}
