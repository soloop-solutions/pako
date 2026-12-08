using Sef.Cloud.Auth;
using Sef.Cloud.Services;
using Sef.Contracts;

namespace Sef.Cloud;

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

public sealed class HttpTenantAccessor(IHttpContextAccessor http) : ICredentialScope
{
    public Guid TenantId => Read(SefClaims.Tenant) ?? throw new SefProblemException(ProblemCodes.Unauthorized, 401, "Authentication is required.");

    public Guid? RegisterId => Read(SefClaims.Register);

    public Guid? CredentialId => Read(SefClaims.Credential);

    public void RequireRegister(Guid registerId)
    {
        _ = TenantId;
        if (RegisterId is { } scoped && scoped != registerId) throw Forbidden();
    }

    private Guid? Read(string type) =>
        http.HttpContext?.User.FindFirst(type)?.Value is { } value && Guid.TryParse(value, out var id) ? id : null;

    private static SefProblemException Forbidden() =>
        new(ProblemCodes.Forbidden, 403, "The credential is limited to another register.");
}
