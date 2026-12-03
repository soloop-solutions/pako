using Pako.Domain.Shared;

namespace Pako.Infrastructure;

public class DateOutOfRangeException(string field) : Exception($"{field} is outside the supported date range.")
{
    public string Field { get; } = field;

    public static bool Outside(DateOnly date) => !DateRules.IsValid(date);
}
