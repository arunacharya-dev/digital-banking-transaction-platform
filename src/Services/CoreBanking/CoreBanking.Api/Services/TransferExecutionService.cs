using CoreBanking.Api.Contracts;
using CoreBanking.Api.Data;
using CoreBanking.Api.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoreBanking.Api.Services;

public enum ExecutionOutcomeKind
{
    Final,            // 200: Succeeded or Declined
    Expired,          // 409: deadline passed, not executed
    InProgress,       // 409: same key still executing (unknown to caller)
    HashConflict,     // 409: same key, different request details
    AccountNotFound   // 404
}

public sealed record ExecutionOutcome(ExecutionOutcomeKind Kind, ExecutionResponse? Response = null);

/// <summary>
/// Executes debits using the two-transaction protocol (architecture §7.1).
/// Transaction 1 records InProgress BEFORE any ledger effect; Transaction 2 debits.
/// </summary>
public sealed class TransferExecutionService(
    CoreBankingDbContext db,
    IOptions<FailureInjectionOptions> failureOptions,
    ILogger<TransferExecutionService> logger)
{
    private const int UniqueIndexViolation = 2601;
    private const int UniqueConstraintViolation = 2627;

    private FailureInjectionOptions FailureInjection => failureOptions.Value;

    public async Task<ExecutionOutcome> ExecuteAsync(ExecuteTransferRequest request, CancellationToken cancellationToken)
    {
        var requestHash = request.ComputeRequestHash();

        var account = await db.Accounts
            .AsNoTracking()
            .Where(a => a.AccountNumber == request.AccountNumber)
            .Select(a => new { a.Id })
            .SingleOrDefaultAsync(cancellationToken);

        if (account is null)
            return new(ExecutionOutcomeKind.AccountNotFound);

        // ---- Transaction 1: register intent. Inserts ONLY if the DB clock is before NotAfter ----
        int inserted;
        try
        {
            inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO CoreTransactions
                    (ExecutionKey, RequestHash, AccountId, Amount, Status, NotAfter, Attempts, CreatedAt)
                SELECT {request.ExecutionKey}, {requestHash}, {account.Id}, {request.Amount},
                       'InProgress', {request.NotAfter}, 1, SYSDATETIMEOFFSET()
                WHERE SYSDATETIMEOFFSET() <= {request.NotAfter}
                """, cancellationToken);
        }
        catch (SqlException ex) when (ex.Number is UniqueIndexViolation or UniqueConstraintViolation)
        {
            return await HandleExistingKeyAsync(request, requestHash, cancellationToken);
        }

        if (inserted == 0)
        {
            logger.LogWarning("Execution {ExecutionKey} rejected: NotAfter {NotAfter} already passed",
                request.ExecutionKey, request.NotAfter);
            return Expired(request.ExecutionKey);
        }

        logger.LogInformation("Execution {ExecutionKey} registered as InProgress", request.ExecutionKey);

        // FAILURE INJECTION (.99): slow core. Keep going even if the caller gives up,
        // exactly like a real core banking system that doesn't know the client timed out.
        if (FailureInjection.ForcesSlowExecution(request.Amount))
        {
            var delay = TimeSpan.FromSeconds(FailureInjection.SlowExecutionDelaySeconds);
            logger.LogWarning("FAILURE INJECTION: delaying execution {ExecutionKey} by {Delay}",
                request.ExecutionKey, delay);
            await Task.Delay(delay, CancellationToken.None);
            return await ExecuteDebitAsync(request.ExecutionKey, CancellationToken.None);
        }

        return await ExecuteDebitAsync(request.ExecutionKey, cancellationToken);
    }

    private async Task<ExecutionOutcome> HandleExistingKeyAsync(
        ExecuteTransferRequest request, string requestHash, CancellationToken cancellationToken)
    {
        var existing = await db.CoreTransactions
            .AsNoTracking()
            .SingleAsync(t => t.ExecutionKey == request.ExecutionKey, cancellationToken);

        if (existing.RequestHash != requestHash)
        {
            logger.LogWarning("Execution {ExecutionKey} reused with different request details", request.ExecutionKey);
            return new(ExecutionOutcomeKind.HashConflict);
        }

        switch (existing.Status)
        {
            case CoreTransactionStatus.Succeeded:
            case CoreTransactionStatus.Declined:
                return new(ExecutionOutcomeKind.Final, ToResponse(existing));

            case CoreTransactionStatus.InProgress:
                return new(ExecutionOutcomeKind.InProgress, ToResponse(existing));

            case CoreTransactionStatus.Expired:
                var rearmed = await db.Database.ExecuteSqlAsync($"""
                    UPDATE CoreTransactions
                    SET Status = 'InProgress', NotAfter = {request.NotAfter}, Attempts = Attempts + 1
                    WHERE ExecutionKey = {request.ExecutionKey}
                      AND Status = 'Expired'
                      AND SYSDATETIMEOFFSET() <= {request.NotAfter}
                    """, cancellationToken);

                if (rearmed == 1)
                {
                    logger.LogInformation("Execution {ExecutionKey} re-armed (attempt {Attempt})",
                        request.ExecutionKey, existing.Attempts + 1);
                    return await ExecuteDebitAsync(request.ExecutionKey, cancellationToken);
                }

                return Expired(request.ExecutionKey);

            default:
                throw new InvalidOperationException($"Unknown status {existing.Status}");
        }
    }

    // ---- Transaction 2: lock, re-check deadline, conditional debit, finalize ----
    private async Task<ExecutionOutcome> ExecuteDebitAsync(Guid executionKey, CancellationToken cancellationToken)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // 1. Lock the execution row. UPDLOCK reads the LATEST committed row (not an RCSI snapshot)
            //    and blocks any other worker for this key until we commit or roll back.
            var rows = await db.Database.SqlQuery<ExecutionRow>($"""
                SELECT ct.Status, ct.AccountId, ct.Amount,
                       CAST(CASE WHEN SYSDATETIMEOFFSET() <= ct.NotAfter THEN 1 ELSE 0 END AS bit) AS WithinDeadline
                FROM CoreTransactions AS ct WITH (UPDLOCK, ROWLOCK)
                WHERE ct.ExecutionKey = {executionKey}
                """).ToListAsync(cancellationToken);
            var row = rows.Single();

            if (row.Status != nameof(CoreTransactionStatus.InProgress))
            {
                await transaction.RollbackAsync(cancellationToken);
                return await CurrentOutcomeAsync(executionKey, cancellationToken);
            }

            // 2. Deadline already passed: never debit.
            if (!row.WithinDeadline)
            {
                await MarkExpiredAsync(executionKey, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                logger.LogWarning("Execution {ExecutionKey} expired before debit", executionKey);
                return Expired(executionKey);
            }

            // FAILURE INJECTION (.98): force a business decline without touching the balance.
            var forcedDecline = FailureInjection.ForcesDecline(row.Amount);
            if (forcedDecline)
                logger.LogWarning("FAILURE INJECTION: forcing InsufficientFunds for {ExecutionKey}", executionKey);

            // 3. Atomic conditional debit: balance check and debit in ONE statement.
            var debited = forcedDecline ? 0 : await db.Database.ExecuteSqlAsync($"""
                UPDATE Accounts
                SET Balance = Balance - {row.Amount}
                WHERE Id = {row.AccountId} AND Status = 'Active' AND Balance >= {row.Amount}
                """, cancellationToken);

            string? declineReason = null;
            if (debited == 0)
            {
                if (forcedDecline)
                {
                    declineReason = "InsufficientFunds";
                }
                else
                {
                    var accountStatus = await db.Accounts
                        .Where(a => a.Id == row.AccountId)
                        .Select(a => a.Status)
                        .SingleAsync(cancellationToken);
                    declineReason = accountStatus == AccountStatus.Closed ? "AccountClosed" : "InsufficientFunds";
                }
            }

            var finalStatus = debited == 1
                ? nameof(CoreTransactionStatus.Succeeded)
                : nameof(CoreTransactionStatus.Declined);

            // 4. Finalize, re-checking the deadline at commit time.
            var finalized = await db.Database.ExecuteSqlAsync($"""
                UPDATE CoreTransactions
                SET Status = {finalStatus}, DeclineReason = {declineReason}, CompletedAt = SYSDATETIMEOFFSET()
                WHERE ExecutionKey = {executionKey}
                  AND Status = 'InProgress'
                  AND SYSDATETIMEOFFSET() <= NotAfter
                """, cancellationToken);

            if (finalized == 0)
            {
                await transaction.RollbackAsync(cancellationToken);
            }
            else
            {
                await transaction.CommitAsync(cancellationToken);
                logger.LogInformation("Execution {ExecutionKey} finalized as {Status} {DeclineReason}",
                    executionKey, finalStatus, declineReason);
                return await CurrentOutcomeAsync(executionKey, cancellationToken);
            }
        }

        // Reached only after the rollback above (transaction disposed): record Expired.
        await MarkExpiredAsync(executionKey, cancellationToken);
        logger.LogWarning("Execution {ExecutionKey} rolled back: deadline passed during debit", executionKey);
        return Expired(executionKey);
    }

    /// <summary>
    /// Reconciliation lookup. Expires a dead InProgress row on read (safe: Transaction 2
    /// never commits after NotAfter, and holds UPDLOCK while running).
    /// </summary>
    public async Task<ExecutionResponse?> GetStatusAsync(Guid executionKey, CancellationToken cancellationToken)
    {
        var expired = await db.Database.ExecuteSqlAsync($"""
            UPDATE CoreTransactions
            SET Status = 'Expired', CompletedAt = SYSDATETIMEOFFSET()
            WHERE ExecutionKey = {executionKey}
              AND Status = 'InProgress'
              AND SYSDATETIMEOFFSET() > NotAfter
            """, cancellationToken);

        if (expired == 1)
            logger.LogWarning("Execution {ExecutionKey} expired on read (InProgress past NotAfter)", executionKey);

        var record = await db.CoreTransactions
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.ExecutionKey == executionKey, cancellationToken);

        return record is null ? null : ToResponse(record);
    }

    private Task<int> MarkExpiredAsync(Guid executionKey, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""
            UPDATE CoreTransactions
            SET Status = 'Expired', CompletedAt = SYSDATETIMEOFFSET()
            WHERE ExecutionKey = {executionKey} AND Status = 'InProgress'
            """, cancellationToken);

    private async Task<ExecutionOutcome> CurrentOutcomeAsync(Guid executionKey, CancellationToken cancellationToken)
    {
        var current = await db.CoreTransactions
            .AsNoTracking()
            .SingleAsync(t => t.ExecutionKey == executionKey, cancellationToken);

        var kind = current.Status switch
        {
            CoreTransactionStatus.Succeeded or CoreTransactionStatus.Declined => ExecutionOutcomeKind.Final,
            CoreTransactionStatus.Expired => ExecutionOutcomeKind.Expired,
            _ => ExecutionOutcomeKind.InProgress
        };
        return new(kind, ToResponse(current));
    }

    private static ExecutionOutcome Expired(Guid executionKey) =>
        new(ExecutionOutcomeKind.Expired,
            new ExecutionResponse(executionKey, CoreTransactionStatus.Expired, "DeadlinePassed", null));

    private static ExecutionResponse ToResponse(CoreTransaction t) =>
        new(t.ExecutionKey, t.Status, t.DeclineReason, t.CompletedAt);
}

/// <summary>Raw-SQL projection used by Transaction 2 (not an EF entity).</summary>
internal sealed class ExecutionRow
{
    public string Status { get; set; } = "";
    public long AccountId { get; set; }
    public decimal Amount { get; set; }
    public bool WithinDeadline { get; set; }
}
