using System.Text.Json.Serialization;
using CoreBanking.Api.Data;
using CoreBanking.Api.Endpoints;
using CoreBanking.Api.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---- 1. Register services (dependency injection container) ----
var connectionString = builder.Configuration.GetConnectionString("CoreBankingDb")
    ?? throw new InvalidOperationException(
        "Connection string 'CoreBankingDb' is not configured. " +
        "Locally: dotnet user-secrets set \"ConnectionStrings:CoreBankingDb\" \"...\"");

builder.Services.AddDbContext<CoreBankingDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddScoped<TransferExecutionService>();
builder.Services.Configure<FailureInjectionOptions>(
    builder.Configuration.GetSection(FailureInjectionOptions.SectionName));

// API contract: enums travel as strings ("Active"), never as numbers (1)
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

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

app.MapHealthChecks("/health/live");
app.MapAccountEndpoints();
app.MapTransferEndpoints();

app.Run();
