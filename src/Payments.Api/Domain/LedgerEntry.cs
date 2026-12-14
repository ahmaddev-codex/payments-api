namespace Payments.Api.Domain;

public enum LedgerEntryType
{
    Credit = 0,
    Debit = 1
}

/// <summary>Append-only record of money movement. This is what the transactions endpoint lists.</summary>
public class LedgerEntry
{
    public long Id { get; private set; }
    public Guid AccountId { get; private set; }
    public Guid PaymentId { get; private set; }
    public long AmountMinor { get; private set; }
    public string Currency { get; private set; } = default!;
    public LedgerEntryType Type { get; private set; }
    public string Description { get; private set; } = default!;
    public DateTime CreatedAt { get; private set; }

    private LedgerEntry() { }

    public static LedgerEntry For(Payment payment, LedgerEntryType type, string description, DateTime now) => new()
    {
        AccountId = payment.AccountId,
        PaymentId = payment.Id,
        AmountMinor = payment.AmountMinor,
        Currency = payment.Currency,
        Type = type,
        Description = description,
        CreatedAt = now
    };
}
