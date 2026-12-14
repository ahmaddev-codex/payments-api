using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Payments.Api.Contracts;
using Payments.Api.Webhooks;

namespace Payments.Tests;

public class PaymentsEndpointTests(PaymentsApiFactory factory) : IClassFixture<PaymentsApiFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    private static CreatePaymentRequest NewRequest(Guid? accountId = null, long amount = 250_000) =>
        new(accountId ?? Guid.NewGuid(), amount, "NGN", "Test payment");

    private async Task<HttpResponseMessage> PostPayment(CreatePaymentRequest body, string? key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments") { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }
        return await _client.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostWebhook(string eventId, string reference, string status, string? secret = null)
    {
        var raw = JsonSerializer.Serialize(new { id = eventId, type = $"charge.{status}", data = new { reference, status } });
        var signature = WebhookSignatureVerifier.Sign(secret ?? PaymentsApiFactory.WebhookSecret, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), raw);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/provider")
        {
            Content = new StringContent(raw, Encoding.UTF8, "application/json")
        };
        request.Headers.Add(WebhookSignatureVerifier.HeaderName, signature);
        return await _client.SendAsync(request);
    }

    private async Task<PaymentResponse> CreatePayment(Guid? accountId = null)
    {
        var response = await PostPayment(NewRequest(accountId), Guid.NewGuid().ToString());
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PaymentResponse>())!;
    }

    [Fact]
    public async Task Retrying_with_same_key_and_body_returns_the_same_payment()
    {
        var body = NewRequest();
        var key = Guid.NewGuid().ToString();

        var first = await PostPayment(body, key);
        var second = await PostPayment(body, key);

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));

        var a = await first.Content.ReadFromJsonAsync<PaymentResponse>();
        var b = await second.Content.ReadFromJsonAsync<PaymentResponse>();
        Assert.Equal(a!.Id, b!.Id);
    }

    [Fact]
    public async Task Concurrent_retries_create_exactly_one_payment()
    {
        var body = NewRequest();
        var key = Guid.NewGuid().ToString();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PostPayment(body, key)));

        var ids = new HashSet<Guid>();
        foreach (var r in responses.Where(r => r.IsSuccessStatusCode))
        {
            ids.Add((await r.Content.ReadFromJsonAsync<PaymentResponse>())!.Id);
        }

        Assert.Single(ids);
        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Accepted, HttpStatusCode.Conflict }));
    }

    [Fact]
    public async Task Same_key_with_different_body_is_rejected()
    {
        var key = Guid.NewGuid().ToString();
        await PostPayment(NewRequest(amount: 1000), key);

        var response = await PostPayment(NewRequest(amount: 9999), key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Missing_idempotency_key_returns_problem_details()
    {
        var response = await PostPayment(NewRequest(), key: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Invalid_amount_fails_validation()
    {
        var response = await PostPayment(NewRequest(amount: 0), Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Webhook_with_bad_signature_is_rejected()
    {
        var payment = await CreatePayment();
        var response = await PostWebhook("evt_bad", payment.Reference, "captured", secret: "wrong-secret");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var current = await _client.GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}");
        Assert.Equal("Pending", current!.Status);
    }

    [Fact]
    public async Task Duplicate_webhook_is_applied_once()
    {
        var payment = await CreatePayment();
        var eventId = $"evt_{Guid.NewGuid():N}";

        var first = await PostWebhook(eventId, payment.Reference, "captured");
        var second = await PostWebhook(eventId, payment.Reference, "captured");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Contains("Duplicate", await second.Content.ReadAsStringAsync());

        var page = await _client.GetFromJsonAsync<PagedResult<TransactionItem>>($"/api/accounts/{payment.AccountId}/transactions");
        Assert.Single(page!.Items);
    }

    [Fact]
    public async Task Late_pending_webhook_does_not_undo_capture()
    {
        var payment = await CreatePayment();

        await PostWebhook($"evt_{Guid.NewGuid():N}", payment.Reference, "captured");
        var late = await PostWebhook($"evt_{Guid.NewGuid():N}", payment.Reference, "pending");

        Assert.Contains("IgnoredStale", await late.Content.ReadAsStringAsync());
        var current = await _client.GetFromJsonAsync<PaymentResponse>($"/api/payments/{payment.Id}");
        Assert.Equal("Captured", current!.Status);
    }

    [Fact]
    public async Task Transactions_paginate_with_cursor_without_gaps_or_duplicates()
    {
        var accountId = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            var p = await CreatePayment(accountId);
            await PostWebhook($"evt_{Guid.NewGuid():N}", p.Reference, "captured");
        }

        var seen = new List<long>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = $"/api/accounts/{accountId}/transactions?limit=2" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}");
            var page = await _client.GetFromJsonAsync<PagedResult<TransactionItem>>(url);
            seen.AddRange(page!.Items.Select(t => t.Id));
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null && pages < 10);

        Assert.Equal(5, seen.Count);
        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task Bad_cursor_returns_400()
    {
        var response = await _client.GetAsync($"/api/accounts/{Guid.NewGuid()}/transactions?cursor=not-a-cursor");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
