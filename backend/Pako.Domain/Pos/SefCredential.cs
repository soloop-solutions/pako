namespace Pako.Domain.Pos;

public class SefCredential
{
    public Guid CompanyId { get; set; }
    public string ProtectedToken { get; set; } = string.Empty;
    public Guid TenantId { get; set; }
    public DateTime SetAt { get; set; }
    public Guid SetByUserId { get; set; }
}
