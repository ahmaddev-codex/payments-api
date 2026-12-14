using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Payments.Api.Domain;

namespace Payments.Api.Data;

public class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<ProcessedWebhookEvent> ProcessedWebhookEvents => Set<ProcessedWebhookEvent>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Payment>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.Reference).IsUnique();
            e.HasIndex(p => new { p.Status, p.CreatedAt }); // reconciliation looks up stale pending payments
            e.Property(p => p.Reference).HasMaxLength(64).IsRequired();
            e.Property(p => p.Currency).HasMaxLength(3).IsRequired();
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(p => p.Version).IsConcurrencyToken();
        });

        b.Entity<LedgerEntry>(e =>
        {
            e.HasKey(l => l.Id);
            // Matches the transactions query: filter by account, newest first, keyset on (CreatedAt, Id).
            e.HasIndex(l => new { l.AccountId, l.CreatedAt, l.Id }).IsDescending(false, true, true);
            e.HasIndex(l => new { l.PaymentId, l.Type }).IsUnique(); // one credit per payment, even under retries
            e.Property(l => l.Currency).HasMaxLength(3).IsRequired();
            e.Property(l => l.Type).HasConversion<string>().HasMaxLength(8);
        });

        b.Entity<IdempotencyRecord>(e =>
        {
            e.HasKey(i => i.Key);
            e.Property(i => i.Key).HasMaxLength(128);
            e.Ignore(i => i.IsComplete);
        });

        b.Entity<ProcessedWebhookEvent>(e =>
        {
            e.HasKey(w => w.EventId);
            e.Property(w => w.EventId).HasMaxLength(128);
        });

        b.Entity<OutboxMessage>(e =>
        {
            e.HasKey(o => o.Id);
            e.HasIndex(o => o.ProcessedAt);
        });
    }

    public static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteErrorCode: 19 }; // SQLITE_CONSTRAINT
}
