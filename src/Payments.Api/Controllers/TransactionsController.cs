using Microsoft.AspNetCore.Mvc;
using Payments.Api.Contracts;
using Payments.Api.Services;

namespace Payments.Api.Controllers;

[ApiController]
[Route("api/accounts/{accountId:guid}/transactions")]
public class TransactionsController(TransactionQueryService transactions) : ControllerBase
{
    /// <summary>Newest first. Pass the returned nextCursor to get the next page.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResult<TransactionItem>), StatusCodes.Status200OK)]
    public Task<PagedResult<TransactionItem>> List(
        Guid accountId,
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken ct) => transactions.ListAsync(accountId, cursor, limit, ct);
}
