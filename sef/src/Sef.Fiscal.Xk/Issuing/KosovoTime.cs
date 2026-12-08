namespace Sef.Fiscal.Xk.Issuing;

public static class KosovoTime
{
    private static readonly TimeZoneInfo Kosovo = FindKosovoZone();

    private static TimeZoneInfo FindKosovoZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/Belgrade");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    public static DateTime LocalTime(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Kosovo);

    public static DateTime UtcFromLocal(DateTime local) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Kosovo), DateTimeKind.Utc);
}
