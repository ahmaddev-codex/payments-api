using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Payments.Api.Data;
using Payments.Api.Domain;
using Payments.Api.Providers;
using Payments.Api.Webhooks;

namespace Payments.Api.Background;

public class ReconciliationOptions
{
    public const string Section = "Reconciliation";
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 300;
    public int StaleAfterMinutes { get; set; } = 10;
    public int BatchSize { get; set; } = 100;
}

/// <summary>
/// Webhooks are a signal, not the source of truth. This job asks the provider directly about payments
/// that have been Pending too long and settles them, so a lost webhook can't leave money in limbo.
/// </summary>
public sealed class ReconciliationService(
    IServiceScopeFactory scopes,
    IOptions<ReconciliationOptions> options,
    TimeProvider clock,
    ILogger<ReconciliationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.IntervalSeconds), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reconciliation run failed");
            }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var provider = scope.ServiceProvider.GetRequiredService<IPaymentProvider>();

        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddMinutes(-options.Value.StaleAfterMinutes);

        var stale = await db.Payments
            .Where(p => (p.Status == PaymentStatus.Pending || p.Status == PaymentStatus.Authorized) && p.CreatedAt < cutoff)
            .OrderBy(p => p.CreatedAt)
            .Take(options.Value.BatchSize)
            .ToListAsync(ct);

        var settled = 0;
        foreach (var payment in stale)
        {
            var charge = await provider.GetChargeAsync(payment.Reference, ct);
            if (charge is null)
            {
                logger.LogWarning("Payment {Reference} not found at provider. Flagging for manual review.", payment.Reference);
                continue;
            }

            payment.AttachProviderId(charge.Id);
            if (ProviderStatusMap.ToPaymentStatus(charge.Status) is { } status && payment.TryTransition(status, now))
            {
                PaymentEffects.Apply(db, payment, now);
                settled++;
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A webhook won the race for one of these payments. Fine: next run picks up anything left.
            logger.LogInformation("Reconciliation lost a race with a webhook; will retry next run.");
            return 0;
        }

        if (settled > 0)
        {
            logger.LogInformation("Reconciliation settled {Count} payments.", settled);
        }

        return settled;
    }
}
