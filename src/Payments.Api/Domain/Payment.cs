namespace Payments.Api.Domain;

public enum PaymentStatus
{
    Pending = 0,
    Authorized = 1,
    Captured = 2,
    Failed = 3,
    Refunded = 4
}

public class Payment
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid AccountId { get; private set; }
    public long AmountMinor { get; private set; }
    public string Currency { get; private set; } = "NGN";

    /// <summary>Our reference. Also sent to the provider as their idempotency key.</summary>
    public string Reference { get; private set; } = default!;

    public string? ProviderPaymentId { get; private set; }
    public PaymentStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }

    /// <summary>Optimistic concurrency token. Changes on every state change.</summary>
    public Guid Version { get; private set; } = Guid.NewGuid();

    private Payment() { }

    public static Payment Create(Guid accountId, long amountMinor, string currency, DateTime now) => new()
    {
        AccountId = accountId,
        AmountMinor = amountMinor,
        Currency = currency.ToUpperInvariant(),
        Reference = $"pay_{Guid.NewGuid():N}",
        Status = PaymentStatus.Pending,
        CreatedAt = now,
        UpdatedAt = now
    };

    public void AttachProviderId(string providerPaymentId)
    {
        ProviderPaymentId ??= providerPaymentId;
    }

    /// <summary>
    /// Moves the payment forward. Returns false (and changes nothing) when the move is not allowed,
    /// which is how late or duplicate webhooks are ignored safely.
    /// </summary>
    public bool TryTransition(PaymentStatus next, DateTime now)
    {
        if (!IsAllowed(Status, next))
        {
            return false;
        }

        Status = next;
        UpdatedAt = now;
        Version = Guid.NewGuid();
        return true;
    }

    public static bool IsAllowed(PaymentStatus from, PaymentStatus to) => (from, to) switch
    {
        (PaymentStatus.Pending, PaymentStatus.Authorized or PaymentStatus.Captured or PaymentStatus.Failed) => true,
        (PaymentStatus.Authorized, PaymentStatus.Captured or PaymentStatus.Failed) => true,
        (PaymentStatus.Captured, PaymentStatus.Refunded) => true,
        _ => false
    };
}
