using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Payments.Api.Domain;
using Payments.Api.Providers;
using Payments.Api.Webhooks;

namespace Payments.Tests;

public class DomainTests
{
    [Theory]
    [InlineData(PaymentStatus.Pending, PaymentStatus.Captured, true)]
    [InlineData(PaymentStatus.Authorized, PaymentStatus.Captured, true)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Refunded, true)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Pending, false)]
    [InlineData(PaymentStatus.Captured, PaymentStatus.Failed, false)]
    [InlineData(PaymentStatus.Failed, PaymentStatus.Captured, false)]
    [InlineData(PaymentStatus.Pending, PaymentStatus.Refunded, false)]
    public void State_machine_only_moves_forward(PaymentStatus from, PaymentStatus to, bool allowed) =>
        Assert.Equal(allowed, Payment.IsAllowed(from, to));

    [Fact]
    public void Signature_outside_tolerance_is_rejected()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = Options.Create(new PaymentProviderOptions { WebhookSecret = "s3cret", WebhookToleranceSeconds = 300 });
        var verifier = new WebhookSignatureVerifier(options, clock);

        const string body = "{\"id\":\"evt_1\"}";
        var header = WebhookSignatureVerifier.Sign("s3cret", clock.GetUtcNow().ToUnixTimeSeconds(), body);

        Assert.True(verifier.IsValid(header, body));
        Assert.False(verifier.IsValid(header, body + " "));   // body tampered

        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(verifier.IsValid(header, body));          // replayed too late
    }

    [Fact]
    public void Previous_secret_still_works_during_rotation()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = Options.Create(new PaymentProviderOptions { WebhookSecret = "new", PreviousWebhookSecret = "old" });
        var verifier = new WebhookSignatureVerifier(options, clock);

        var header = WebhookSignatureVerifier.Sign("old", clock.GetUtcNow().ToUnixTimeSeconds(), "{}");

        Assert.True(verifier.IsValid(header, "{}"));
    }
}
