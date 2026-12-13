using System.Globalization;

namespace Pako.Tests.Chaos;

internal static class SoakBudget
{
    public const string EnvironmentVariable = "PAKO_SOAK";
    public const string FactorVariable = "PAKO_SOAK_BUDGET_FACTOR";
    public const int Headroom = 3;

    public static bool Enabled => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public static double Factor(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) && factor > 0 ? factor : 1d;

    public static TimeSpan Time(string name, TimeSpan baseline) => Time(name, baseline, Environment.GetEnvironmentVariable(FactorVariable));

    public static TimeSpan Time(string name, TimeSpan baseline, string? factor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return baseline * Headroom * Factor(factor);
    }

    public static string Within(string name, TimeSpan baseline, TimeSpan measured)
    {
        var limit = Time(name, baseline);
        Assert.True(measured <= limit, $"{name} took {measured.TotalSeconds:0.000} s, over its budget of {limit.TotalSeconds:0.000} s (baseline {baseline.TotalSeconds:0.000} s x {Headroom} x {FactorVariable}).");
        return $"soak {name}: {measured.TotalSeconds:0.000} s (baseline {baseline.TotalSeconds:0.000} s, limit {limit.TotalSeconds:0.000} s)";
    }
}

public sealed class SoakFactAttribute : FactAttribute
{
    public SoakFactAttribute()
    {
        if (!SoakBudget.Enabled) Skip = $"Soak test: set {SoakBudget.EnvironmentVariable}=1 to run it.";
    }
}
