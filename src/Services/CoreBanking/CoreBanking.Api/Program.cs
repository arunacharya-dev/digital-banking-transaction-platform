using CoreBanking.Api.Data;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---- 1. Register services (dependency injection container) ----
var connectionString = builder.Configuration.GetConnectionString("CoreBankingDb")
    ?? throw new InvalidOperationException(
        "Connection string 'CoreBankingDb' is not configured. " +
        "Locally: dotnet user-secrets set \"ConnectionStrings:CoreBankingDb\" \"...\"");

builder.Services.AddDbContext<CoreBankingDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

// ---- Development-only test data ----
if (app.Environment.IsDevelopment())
{
    await DevDataSeeder.SeedAsync(app.Services);
}

// ---- 2. Configure the HTTP request pipeline ----
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Liveness: "is the process running?" (Kubernetes uses this on Day 14)
app.MapHealthChecks("/health/live");

app.Run();
