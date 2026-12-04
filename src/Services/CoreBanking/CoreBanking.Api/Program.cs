var builder = WebApplication.CreateBuilder(args);

// ---- 1. Register services (dependency injection container) ----
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

// ---- 2. Configure the HTTP request pipeline ----
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Liveness: "is the process running?" (Kubernetes uses this on Day 14)
app.MapHealthChecks("/health/live");

app.Run();
