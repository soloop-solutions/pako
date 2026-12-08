using Sef.Cloud.Services;
using Sef.Contracts;

namespace Sef.Cloud;

public interface ITenantAccessor
{
    Guid TenantId { get; }
}

public sealed class DenyAllTenantAccessor : ITenantAccessor
{
    public Guid TenantId => throw new SefProblemException(ProblemCodes.Unauthorized, 401, "Authentication is required.");
}
