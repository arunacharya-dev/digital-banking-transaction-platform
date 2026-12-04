using CoreBanking.Api.Domain;

namespace CoreBanking.Api.Contracts;

/// <summary>Result of an execution request or a status lookup.</summary>
public sealed record ExecutionResponse(
    Guid ExecutionKey,
    CoreTransactionStatus Status,
    string? DeclineReason,
    DateTimeOffset? CompletedAt);
