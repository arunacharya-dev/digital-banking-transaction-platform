namespace CoreBanking.Api.Domain;

public enum AccountStatus : byte
{
    Active = 1,
    Closed = 2
}

public class Account
{
    public long Id { get; set; }
    public Guid CustomerId { get; set; }          // Identity service's customer; no FK across services
    public required string AccountNumber { get; set; }
    public required string Currency { get; set; } // "INR"
    public decimal Balance { get; set; }
    public AccountStatus Status { get; set; } = AccountStatus.Active;
    public DateTimeOffset CreatedAt { get; set; }
    public byte[] RowVersion { get; set; } = [];   // SQL Server rowversion: concurrency token
}
