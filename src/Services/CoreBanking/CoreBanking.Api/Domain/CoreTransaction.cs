namespace CoreBanking.Api.Domain;

public enum CoreTransactionStatus : byte
{
    InProgress = 1,
    Succeeded = 2,
    Declined = 3,
    Expired = 4
}

public class CoreTransaction
{
    public long Id { get; set; }                   // surrogate key, sequential (clustered index)
    public Guid ExecutionKey { get; set; }         // idempotency key, UNIQUE
    public required string RequestHash { get; set; } // SHA-256 of key fields, detects key reuse
    public long AccountId { get; set; }
    public Account Account { get; set; } = null!;  // navigation, loaded by EF
    public decimal Amount { get; set; }
    public CoreTransactionStatus Status { get; set; }
    public DateTimeOffset NotAfter { get; set; }   // never commit after this (§7.1)
    public string? DeclineReason { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public byte[] RowVersion { get; set; } = [];
}
