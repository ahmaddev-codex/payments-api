using Microsoft.EntityFrameworkCore;
using Payments.Api.Data;

namespace Payments.Api.Background;

/// <summary>
/// Publishes outbox messages written in the same transaction as the state change.
/// Here it logs; in production this would push to a queue (Service Bus, RabbitMQ, etc.).
/// At-least-once delivery, so consumers must be idempotent on message Id.
/// </summary>
public sealed class OutboxDispatcher(IServiceScopeFactory scopes, TimeProvider clock, ILogger<OutboxDispatcher> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await DispatchBatchAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Outbox dispatch failed");
            }
        }
    }

    private async Task DispatchBatchAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();

        var batch = await db.OutboxMessages
            .Where(m => m.ProcessedAt == null && m.Attempts < 10)
            .OrderBy(m => m.OccurredAt)
            .Take(50)
            .ToListAsync(ct);

        foreach (var message in batch)
        {
            message.Attempts++;
            logger.LogInformation("Publishing {Type} {MessageId}: {Payload}", message.Type, message.Id, message.Payload);
            message.ProcessedAt = clock.GetUtcNow().UtcDateTime;
        }

        await db.SaveChangesAsync(ct);
    }
}
