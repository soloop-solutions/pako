using Sef.Contracts;
using Sef.Core;
using Sef.Hosting;

namespace Sef.Local;

public sealed class UnboundMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        var unbound = path.StartsWithSegments("/v1") && context.User.Identity?.IsAuthenticated == true && !context.User.HasClaim(c => c.Type == SefClaims.Tenant);
        if (unbound)
        {
            if (HttpMethods.IsGet(context.Request.Method) && path.Equals("/v1/tenant", StringComparison.OrdinalIgnoreCase))
            {
                await context.Response.WriteAsJsonAsync(new TenantResponse(Guid.Empty, null));
                return;
            }
            if (!(HttpMethods.IsPut(context.Request.Method) && path.Equals("/v1/local/tenant", StringComparison.OrdinalIgnoreCase)))
            {
                throw new SefProblemException(ProblemCodes.TenantUnbound, 409, "No tenant is bound to this installation yet.");
            }
        }
        await next(context);
    }
}
