using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Payments.Api.Contracts;
using Payments.Api.Data;

namespace Payments.Api.Services;

public class TransactionQueryService(PaymentsDbContext db)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    /// <summary>
    /// Keyset pagination on (CreatedAt DESC, Id DESC). Cost stays flat on page 1 or page 1,000,
    /// unlike OFFSET, and it uses the composite index on LedgerEntries.
    /// </summary>
    public async Task<PagedResult<TransactionItem>> ListAsync(Guid accountId, string? cursor, int? limit, CancellationToken ct)
    {
        var pageSize = Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize);

        var query = db.LedgerEntries
            .AsNoTracking()
            .Where(l => l.AccountId == accountId);

        if (TryDecodeCursor(cursor, out var createdAt, out var id))
        {
            query = query.Where(l => l.CreatedAt < createdAt || (l.CreatedAt == createdAt && l.Id < id));
        }

        // Project straight to the DTO: one query, only the columns we need, no navigation loading (no N+1).
        var rows = await query
            .OrderByDescending(l => l.CreatedAt)
            .ThenByDescending(l => l.Id)
            .Take(pageSize + 1)
            .Select(l => new TransactionItem(
                l.Id, l.PaymentId, l.AmountMinor, l.Currency, l.Type.ToString(), l.Description, l.CreatedAt))
            .ToListAsync(ct);

        string? next = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            next = EncodeCursor(last.CreatedAt, last.Id);
        }

        return new PagedResult<TransactionItem>(rows, next);
    }

    internal static string EncodeCursor(DateTime createdAt, long id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{createdAt.Ticks.ToString(CultureInfo.InvariantCulture)}:{id.ToString(CultureInfo.InvariantCulture)}"));

    internal static bool TryDecodeCursor(string? cursor, out DateTime createdAt, out long id)
    {
        createdAt = default;
        id = default;
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return false;
        }

        try
        {
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split(':');
            if (parts.Length == 2
                && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out id))
            {
                createdAt = new DateTime(ticks, DateTimeKind.Utc);
                return true;
            }
        }
        catch (FormatException)
        {
        }

        throw new ArgumentException("Invalid cursor.", nameof(cursor));
    }
}
