namespace Pako.Domain.Shared;

public static class DateRules
{
    public static readonly DateOnly Min = new(1990, 1, 1);
    public static readonly DateOnly Max = new(2100, 12, 31);

    public static bool IsValid(DateOnly date) => date >= Min && date <= Max;

    public static bool IsValid(DateOnly? date) => date is null || IsValid(date.Value);
}
