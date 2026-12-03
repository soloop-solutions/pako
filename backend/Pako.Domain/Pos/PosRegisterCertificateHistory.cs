namespace Pako.Domain.Pos;

public class PosRegisterCertificateHistory
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid RegisterId { get; set; }
    public string CertificatePem { get; set; } = string.Empty;
    public string? CertificateThumbprint { get; set; }
    public DateTime? CertificateNotAfter { get; set; }
    public DateTime ReplacedAt { get; set; }
    public Guid? ReplacedByUserId { get; set; }
}
