using FluentValidation;

namespace Payments.Api.Contracts;

public record CreatePaymentRequest(Guid AccountId, long AmountMinor, string Currency, string? Description);

public record PaymentResponse(
    Guid Id,
    string Reference,
    Guid AccountId,
    long AmountMinor,
    string Currency,
    string Status,
    DateTime CreatedAt);

public record TransactionItem(long Id, Guid PaymentId, long AmountMinor, string Currency, string Type, string Description, DateTime CreatedAt);

public record PagedResult<T>(IReadOnlyList<T> Items, string? NextCursor);

public class CreatePaymentRequestValidator : AbstractValidator<CreatePaymentRequest>
{
    private static readonly HashSet<string> SupportedCurrencies = ["NGN", "USD", "GBP"];

    public CreatePaymentRequestValidator()
    {
        RuleFor(x => x.AccountId).NotEmpty();
        RuleFor(x => x.AmountMinor).GreaterThan(0).LessThanOrEqualTo(100_000_000_00);
        RuleFor(x => x.Currency)
            .NotEmpty()
            .Must(c => SupportedCurrencies.Contains(c.ToUpperInvariant()))
            .WithMessage("Currency must be one of NGN, USD or GBP.");
        RuleFor(x => x.Description).MaximumLength(200);
    }
}
