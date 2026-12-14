namespace Payments.Api.Domain;

public class IdempotencyRecord
{
    public string Key { get; set; } = default!;
    public string RequestHash { get; set; } = default!;
    public Guid? PaymentId { get; set; }
    public int? ResponseStatusCode { get; set; }
    public string? ResponseBody { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsComplete => ResponseStatusCode is not null;
}

public class ProcessedWebhookEvent
{
    public string EventId { get; set; } = default!;
    public string EventType { get; set; } = default!;
    public DateTime ReceivedAt { get; set; }
}

public class OutboxMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = default!;
    public string Payload { get; set; } = default!;
    public DateTime OccurredAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public int Attempts { get; set; }
}
