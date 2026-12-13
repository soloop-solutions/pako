namespace Sef.Core;

public interface ITenantAccessor
{
    Guid TenantId { get; }
}

public interface ICredentialScope : ITenantAccessor
{
    Guid? RegisterId { get; }
    Guid? CredentialId { get; }
    void RequireRegister(Guid registerId);
}
