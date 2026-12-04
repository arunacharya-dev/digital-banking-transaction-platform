namespace CoreBanking.Api.Services;

/// <summary>
/// Deterministic failure simulation, bound from the "FailureInjection" config section.
/// Enabled ONLY in appsettings.Development.json; disabled by default everywhere else.
/// </summary>
public sealed class FailureInjectionOptions
{
    public const string SectionName = "FailureInjection";

    public bool Enabled { get; set; }
    public int SlowExecutionDelaySeconds { get; set; } = 15;

    public bool ForcesDecline(decimal amount) => Enabled && Cents(amount) == 98;
    public bool ForcesSlowExecution(decimal amount) => Enabled && Cents(amount) == 99;

    private static int Cents(decimal amount) => (int)(amount % 1 * 100);
}
