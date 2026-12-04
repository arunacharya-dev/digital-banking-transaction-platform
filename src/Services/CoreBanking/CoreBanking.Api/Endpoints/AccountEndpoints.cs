using CoreBanking.Api.Contracts;
using CoreBanking.Api.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace CoreBanking.Api.Endpoints;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/internal/customers/{customerId:guid}/accounts", GetCustomerAccountsAsync)
           .WithName("GetCustomerAccounts")
           .WithTags("Accounts");

        return app;
    }

    private static async Task<Ok<List<AccountResponse>>> GetCustomerAccountsAsync(
        Guid customerId,
        CoreBankingDbContext db,
        CancellationToken cancellationToken)
    {
        var accounts = await db.Accounts
            .AsNoTracking()
            .Where(a => a.CustomerId == customerId)
            .OrderBy(a => a.AccountNumber)
            .Select(a => new AccountResponse(a.AccountNumber, a.Currency, a.Balance, a.Status))
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(accounts);
    }
}
