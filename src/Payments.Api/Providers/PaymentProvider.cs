using System.Net.Http.Json;

namespace Payments.Api.Providers;

public class PaymentProviderOptions
{
    public const string Section = "PaymentProvider";

    public string BaseUrl { get; set; } = "https://sandbox.provider.example/";
    public string ApiKey { get; set; } = "";          // from user-secrets / Key Vault, never appsettings
    public string WebhookSecret { get; set; } = "";   // same
    public string? PreviousWebhookSecret { get; set; } // accepted during secret rotation
    public int WebhookToleranceSeconds { get; set; } = 300;
    public bool UseFake { get; set; }
}

public record ProviderChargeRequest(string Reference, long AmountMinor, string Currency, string? Description);

public record ProviderCharge(string Id, string Reference, string Status);

public interface IPaymentProvider
{
    /// <summary>Creates a charge. The reference is sent as the provider's idempotency key, so retries never double charge.</summary>
    Task<ProviderCharge> CreateChargeAsync(ProviderChargeRequest request, CancellationToken ct);

    Task<ProviderCharge?> GetChargeAsync(string reference, CancellationToken ct);
}

/// <summary>Typed HttpClient. Timeouts, retries and the circuit breaker are configured in Program.cs.</summary>
public sealed class HttpPaymentProvider(HttpClient http) : IPaymentProvider
{
    public async Task<ProviderCharge> CreateChargeAsync(ProviderChargeRequest request, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/charges")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("Idempotency-Key", request.Reference);

        using var response = await http.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<ProviderCharge>(ct)
               ?? throw new InvalidOperationException("Provider returned an empty charge.");
    }

    public async Task<ProviderCharge?> GetChargeAsync(string reference, CancellationToken ct)
    {
        using var response = await http.GetAsync($"v1/charges/by-reference/{Uri.EscapeDataString(reference)}", ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ProviderCharge>(ct);
    }
}

/// <summary>Local stand-in so the API runs without a real provider account. Idempotent by reference.</summary>
public sealed class FakePaymentProvider : IPaymentProvider
{
    private readonly Dictionary<string, ProviderCharge> _charges = new();
    private readonly object _gate = new();

    public Task<ProviderCharge> CreateChargeAsync(ProviderChargeRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_charges.TryGetValue(request.Reference, out var charge))
            {
                charge = new ProviderCharge($"ch_{Guid.NewGuid():N}", request.Reference, "pending");
                _charges[request.Reference] = charge;
            }

            return Task.FromResult(charge);
        }
    }

    public Task<ProviderCharge?> GetChargeAsync(string reference, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_charges.TryGetValue(reference, out var c) ? c : null);
        }
    }
}

public static class ProviderStatusMap
{
    public static Domain.PaymentStatus? ToPaymentStatus(string providerStatus) => providerStatus.ToLowerInvariant() switch
    {
        "pending" => Domain.PaymentStatus.Pending,
        "authorized" => Domain.PaymentStatus.Authorized,
        "succeeded" or "captured" => Domain.PaymentStatus.Captured,
        "failed" => Domain.PaymentStatus.Failed,
        "refunded" => Domain.PaymentStatus.Refunded,
        _ => null
    };
}
