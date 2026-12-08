namespace Pako.Domain.Pos;

public static class SefShadowOutcome
{
    public const string Matched = "Matched";
    public const string Mismatch = "Mismatch";
    public const string Failed = "Failed";
}

public class SefShadowResult
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid OrderId { get; set; }
    public string Outcome { get; set; } = string.Empty;
    public string? Fields { get; set; }
    public DateTime At { get; set; }
}
