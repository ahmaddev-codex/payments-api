namespace Payments.Api.Services;

/// <summary>Same idempotency key reused with a different request body.</summary>
public sealed class IdempotencyKeyReusedException(string key)
    : Exception($"Idempotency key '{key}' was already used with a different request.");

/// <summary>A request with this key is still being processed.</summary>
public sealed class IdempotencyRequestInProgressException(string key)
    : Exception($"A request with idempotency key '{key}' is still in progress. Retry shortly.");

public sealed class NotFoundException(string message) : Exception(message);
