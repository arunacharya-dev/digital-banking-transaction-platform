using CoreBanking.Api.Contracts;
using CoreBanking.Api.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CoreBanking.Api.Endpoints;

public static class TransferEndpoints
{
    public static IEndpointRouteBuilder MapTransferEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/internal/transfers", ExecuteTransferAsync)
           .WithName("ExecuteTransfer")
           .WithTags("Transfers");

        app.MapGet("/internal/transfers/{executionKey:guid}", GetTransferStatusAsync)
           .WithName("GetTransferStatus")
           .WithTags("Transfers");

        return app;
    }

    private static async Task<Results<Ok<ExecutionResponse>, Conflict<ExecutionResponse>, ValidationProblem, ProblemHttpResult>>
        ExecuteTransferAsync(
            ExecuteTransferRequest request,
            TransferExecutionService service,
            CancellationToken cancellationToken)
    {
        var errors = request.Validate();
        if (errors.Count > 0)
            return TypedResults.ValidationProblem(errors);

        var outcome = await service.ExecuteAsync(request, cancellationToken);

        return outcome.Kind switch
        {
            ExecutionOutcomeKind.Final => TypedResults.Ok(outcome.Response!),
            ExecutionOutcomeKind.Expired or ExecutionOutcomeKind.InProgress => TypedResults.Conflict(outcome.Response!),
            ExecutionOutcomeKind.HashConflict => TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "ExecutionKey reused with different request details",
                detail: "The same ExecutionKey was already used for a different account, beneficiary or amount."),
            ExecutionOutcomeKind.AccountNotFound => TypedResults.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Account not found",
                detail: $"No account with number '{request.AccountNumber}'."),
            _ => throw new InvalidOperationException($"Unhandled outcome {outcome.Kind}")
        };
    }
     private static async Task<Results<Ok<ExecutionResponse>, NotFound>> GetTransferStatusAsync(
        Guid executionKey,
        TransferExecutionService service,
        CancellationToken cancellationToken)
    {
        var response = await service.GetStatusAsync(executionKey, cancellationToken);
        return response is null ? TypedResults.NotFound() : TypedResults.Ok(response);
    }
}
