using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Payments.Api.Data;
using Payments.Api.Domain;
using Payments.Api.Providers;

namespace Payments.Api.Webhooks;

public record ProviderWebhookEvent(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("data")] ProviderWebhookData Data);

public record ProviderWebhookData(
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("status")] string Status);

public enum WebhookOutcome
{
    Applied,
    Duplicate,
    IgnoredStale,
    UnknownPayment
}

public class WebhookProcessor(PaymentsDbContext db, TimeProvider clock, ILogger<WebhookProcessor> logger)
{
    public async Task<WebhookOutcome> ProcessAsync(ProviderWebhookEvent evt, CancellationToken ct)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ProcessOnceAsync(evt, ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                // Another event changed the same payment at the same time. Reload and try again.
                db.ChangeTracker.Clear();
                logger.LogInformation("Concurrency conflict on event {EventId}, retrying (attempt {Attempt}).", evt.Id, attempt);
            }
        }
    }

    private async Task<WebhookOutcome> ProcessOnceAsync(ProviderWebhookEvent evt, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Dedupe: the event ID has a unique key, so the second delivery fails to insert.
        db.ProcessedWebhookEvents.Add(new ProcessedWebhookEvent { EventId = evt.Id, EventType = evt.Type, ReceivedAt = now });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (PaymentsDbContext.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            logger.LogInformation("Duplicate webhook {EventId} ignored.", evt.Id);
            return WebhookOutcome.Duplicate;
        }

        var payment = await db.Payments.SingleOrDefaultAsync(p => p.Reference == evt.Data.Reference, ct);
        if (payment is null)
        {
            // Keep the event recorded, reconciliation will flag the mismatch.
            await tx.CommitAsync(ct);
            logger.LogWarning("Webhook {EventId} references unknown payment {Reference}.", evt.Id, evt.Data.Reference);
            return WebhookOutcome.UnknownPayment;
        }

        var target = ProviderStatusMap.ToPaymentStatus(evt.Data.Status);
        if (target is null || !payment.TryTransition(target.Value, now))
        {
            // Out of order (e.g. "pending" after "captured") or unknown status: state only moves forward.
            await tx.CommitAsync(ct);
            logger.LogInformation("Webhook {EventId} ({Status}) ignored for payment in state {Current}.",
                evt.Id, evt.Data.Status, payment.Status);
            return WebhookOutcome.IgnoredStale;
        }

        PaymentEffects.Apply(db, payment, now);

        // Payment update, ledger entry, outbox message and the dedupe row commit together, or not at all.
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return WebhookOutcome.Applied;
    }
}

public static class PaymentEffects
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Side effects of a state change: ledger entry plus an outbox event.</summary>
    public static void Apply(PaymentsDbContext db, Payment payment, DateTime now)
    {
        if (payment.Status == PaymentStatus.Captured)
        {
            db.LedgerEntries.Add(LedgerEntry.For(payment, LedgerEntryType.Credit, $"Payment {payment.Reference} captured", now));
        }
        else if (payment.Status == PaymentStatus.Refunded)
        {
            db.LedgerEntries.Add(LedgerEntry.For(payment, LedgerEntryType.Debit, $"Payment {payment.Reference} refunded", now));
        }

        db.OutboxMessages.Add(new OutboxMessage
        {
            Type = $"payment.{payment.Status.ToString().ToLowerInvariant()}",
            Payload = JsonSerializer.Serialize(new { payment.Id, payment.Reference, Status = payment.Status.ToString() }, Json),
            OccurredAt = now
        });
    }
}
