using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CoreBanking.Api.Contracts;

/// <summary>Request from the Transfer Service to debit an account.</summary>
public sealed record ExecuteTransferRequest(
    Guid ExecutionKey,
    string AccountNumber,
    string BeneficiaryAccountNumber,
    decimal Amount,
    DateTimeOffset NotAfter)
{
    /// <summary>Returns field errors; empty when the request is valid.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();

        if (ExecutionKey == Guid.Empty)
            errors[nameof(ExecutionKey)] = ["ExecutionKey is required."];

        if (string.IsNullOrWhiteSpace(AccountNumber))
            errors[nameof(AccountNumber)] = ["AccountNumber is required."];

        if (string.IsNullOrWhiteSpace(BeneficiaryAccountNumber))
            errors[nameof(BeneficiaryAccountNumber)] = ["BeneficiaryAccountNumber is required."];

        if (Amount <= 0)
            errors[nameof(Amount)] = ["Amount must be greater than zero."];
        else if (decimal.Round(Amount, 2) != Amount)
            errors[nameof(Amount)] = ["Amount can have at most two decimal places."];

        if (NotAfter == default)
            errors[nameof(NotAfter)] = ["NotAfter is required."];

        return errors;
    }

    /// <summary>
    /// SHA-256 of the fields that define WHAT is being executed.
    /// NotAfter is deliberately excluded: a retry re-sends the same transfer with a new deadline.
    /// </summary>
    public string ComputeRequestHash()
    {
        var canonical = string.Create(CultureInfo.InvariantCulture,
            $"{ExecutionKey:N}|{AccountNumber}|{BeneficiaryAccountNumber}|{Amount:F2}");

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
