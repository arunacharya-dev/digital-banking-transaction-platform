using CoreBanking.Api.Domain;

namespace CoreBanking.Api.Contracts;

/// <summary>Public contract for an account. Never exposes Id or RowVersion.</summary>
public sealed record AccountResponse(
    string AccountNumber,
    string Currency,
    decimal Balance,
    AccountStatus Status);
