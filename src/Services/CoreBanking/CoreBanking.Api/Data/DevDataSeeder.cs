using CoreBanking.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Data;

/// <summary>
/// Inserts synthetic test accounts. Runs ONLY in the Development environment.
/// Customer IDs are fixed: the Identity service seeds the same customers.
/// </summary>
public static class DevDataSeeder
{
    public static readonly Guid PriyaCustomerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid RahulCustomerId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static async Task SeedAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        // DbContext is scoped: outside an HTTP request we must create a scope ourselves.
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreBankingDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DevDataSeeder");

        if (await db.Accounts.AnyAsync(cancellationToken))
        {
            logger.LogInformation("Seed skipped: accounts already exist.");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        Account[] accounts =
        [
            new() { CustomerId = PriyaCustomerId, AccountNumber = "100000000001", Currency = "INR", Balance = 1_000_000.00m, CreatedAt = now },
            new() { CustomerId = PriyaCustomerId, AccountNumber = "100000000002", Currency = "INR", Balance = 5_000.00m,     CreatedAt = now },
            new() { CustomerId = RahulCustomerId, AccountNumber = "100000000003", Currency = "INR", Balance = 250_000.00m,   CreatedAt = now },
            new() { CustomerId = RahulCustomerId, AccountNumber = "100000000004", Currency = "INR", Balance = 0.00m,         CreatedAt = now, Status = AccountStatus.Closed },
        ];

        db.Accounts.AddRange(accounts);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Seeded {Count} development accounts.", accounts.Length);
    }
}
